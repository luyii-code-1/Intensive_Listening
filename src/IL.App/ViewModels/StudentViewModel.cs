using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IL.App.Services;
using IL.Core.Ilp;
using IL.Core.Models;
using IL.Core.Playback;
using IL.Core.Settings;
using IL.Core.Student;

namespace IL.App.ViewModels;

public sealed class LessonListItem(LessonRef lesson)
{
    public LessonRef Lesson { get; } = lesson;
    public string Id => Lesson.Id;
    public string Title => Lesson.Manifest.Title;
    public string Detail => $"{Lesson.Manifest.Duration:mm\\:ss} · v{Lesson.Manifest.PackageVersion}";
    private Task<int?>? _cueCount;
    public Task<int?> GetCueCountAsync() => _cueCount ??= ReadCueCountAsync();

    private async Task<int?> ReadCueCountAsync()
    {
        try { return await IlpLibrary.ReadCueCountAsync(Lesson); }
        catch (Exception ex) when (ex is IlpException or IOException or UnauthorizedAccessException) { return null; }
    }
}
public sealed record CueRow(int Index, SrtCue Cue)
{
    public string Time => Cue.Start.ToString(@"mm\:ss");
    public string Text => Cue.Text;
}

public partial class StudentViewModel : ObservableObject, IAsyncDisposable
{
    private readonly Func<IAudioPlayer> _factory;
    private readonly Action<Action> _dispatch;
    private readonly IlpLibrary _library;
    private readonly IlpImporter _importer;
    private readonly LessonProgressStore _progressStore;
    private readonly AppSettingsStore _settings;
    private readonly SemaphoreSlim _operations = new(1, 1), _progressLock = new(1, 1);
    private Dictionary<string, LessonProgress> _progress = [];
    private bool _progressLoaded;
    private HashSet<string> _revealed = [];
    private readonly HashSet<string> _revealedMaterials = [], _hiddenMaterials = [];
    private IAudioPlayer? _player;
    private ImportedLesson? _lesson;
    private string? _audioPath, _playerSource;
    private int _generation, _playerUpdatePending, _playbackEpoch;
    private bool _progressSavePending;
    private int? _preroll, _returnCue;
    private TimeSpan? _repeatEnd;
    private DateTimeOffset _lastProgressSave;
    private bool _switching, _disposed, _clearingSelection;

    public StudentViewModel(Func<IAudioPlayer> factory, string libraryDirectory, LessonProgressStore progressStore,
        AppSettingsStore settings, Action<Action>? dispatch = null)
    {
        _factory = factory; _library = new(libraryDirectory); _importer = new(libraryDirectory);
        _progressStore = progressStore; _settings = settings; _dispatch = dispatch ?? (action => action());
    }
    public ObservableCollection<LessonListItem> Lessons { get; } = [];
    public ObservableCollection<CueRow> Cues { get; } = [];
    public ObservableCollection<LessonQuestion> Questions { get; } = [];
    public IReadOnlyList<double> PlaybackRates { get; } = [0.5, 0.75, 0.8, 1, 1.25, 1.5, 2];
    public Task CurrentLoad { get; private set; } = Task.CompletedTask;
    public ImportedLesson? CurrentLesson => _lesson;
    public bool HasMedia => _audioPath is not null;
    public bool HasTranscript => _lesson is not null;
    public string? AudioPath => _audioPath;
    public LessonMaterial? ActiveMaterial => _lesson?.Manifest.Exercises.MaterialForCue(ActiveCue?.Index ?? -1);
    public LessonProgress? ProgressFor(string id) => _progress.GetValueOrDefault(id);
    public bool MaterialClozeVisible => ActiveMaterial is { } material &&
        (_revealedMaterials.Contains(material.Id) || ShowAllCloze && !_hiddenMaterials.Contains(material.Id));
    public bool CanPlay => _audioPath is not null && !IsBusy;
    public bool CanReturn => _returnCue is not null;
    public string PlayLabel => IsPlaying ? "暂停" : "播放";
    public string PositionLabel => FormatTime(PositionSeconds);
    public string DurationLabel => FormatTime(DurationSeconds);
    public IReadOnlySet<string> RevealedCloze => _revealed;
    public event Action? PresentationChanged;
    public event Action? NavigationRequested;
    public bool IsScrubbing { get; set; }

    [ObservableProperty] private LessonListItem? selectedLesson;
    [ObservableProperty] private CueRow? activeCue;
    [ObservableProperty] private string title = "精听";
    [ObservableProperty] private string status = "选择课程或导入精听包";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanPlay))] private bool isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlayLabel))] private bool isPlaying;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PositionLabel))] private double positionSeconds;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DurationLabel))] private double durationSeconds;
    [ObservableProperty] private double seekPositionSeconds;
    [ObservableProperty] private double playbackRate = 1;
    [ObservableProperty] private double volume = 1;
    [ObservableProperty] private bool singleSentenceLoop;
    [ObservableProperty] private bool showSubtitles = true;
    [ObservableProperty] private bool showAllCloze;
    [ObservableProperty] private bool followTranscript = true;
    [ObservableProperty] private bool revealAnswer;
    [ObservableProperty] private int transcriptFontSize = 18;
    [ObservableProperty] private int transcriptBlurIntensity = AppSettings.MaxTranscriptBlurIntensity;

    partial void OnSelectedLessonChanged(LessonListItem? value)
    {
        if (_clearingSelection) return;
        var item = value;
        SelectLesson(item);
    }
    private void SelectLesson(LessonListItem? item, string? expectedFingerprint = null)
    {
        var generation = ++_generation;
        CurrentLoad = RunAsync(async () =>
        {
            if (generation != _generation) return;
            if (item is not null) await EnsureProgressLoadedAsync();
            await CloseMediaAsync();
            if (item is null) { Title = "精听"; return; }
            _switching = true;
            try
            {
                var lesson = await _library.LoadByIdAsync(item.Id) ?? throw new IOException("课程文件缺失或完整性校验失败");
                if (generation != _generation) return;
                if (expectedFingerprint is not null && lesson.Manifest.ContentFingerprint() != expectedFingerprint)
                    throw new IOException("本地课程内容已变更，请刷新云端课程。");
                _lesson = lesson; _audioPath = lesson.AudioPath;
                Title = lesson.Manifest.Title;
                DurationSeconds = lesson.Manifest.Duration.TotalSeconds;
                foreach (var (cue, index) in lesson.Cues.Select((c, i) => (c, i))) Cues.Add(new(index, cue));
                var settings = await _settings.LoadAsync();
                TranscriptFontSize = settings.TranscriptFontSize;
                var saved = _progress.GetValueOrDefault(lesson.Id);
                _revealed = saved?.RevealedCloze.ToHashSet() ?? [];
                var resume = TimeSpan.FromMilliseconds(saved?.PositionMs ?? 0);
                if (saved is null && settings.SkipOpeningPrompts && lesson.Manifest.Exercises.Questions.FirstOrDefault() is { } question
                    && lesson.Manifest.Exercises.MaterialForQuestion(question.Id) is { CueIndexes.Count: > 0 } material
                    && material.CueIndexes[0] < Cues.Count)
                {
                    _preroll = material.CueIndexes[0];
                    resume = PlaybackNavigation.CueNavigationPosition(Cues[_preroll.Value].Cue);
                }
                UpdatePosition(resume);
                await EnsurePlayerLoadedAsync();
                Status = $"{Cues.Count} 条字幕 · v{lesson.Manifest.PackageVersion}";
                await SaveProgressAsync();
                OnPropertyChanged(nameof(HasMedia)); OnPropertyChanged(nameof(HasTranscript));
                PresentationChanged?.Invoke();
            }
            catch
            {
                await CloseMediaAsync(saveProgress: false);
                throw;
            }
            finally { _switching = false; OnPropertyChanged(nameof(CanPlay)); }
        }, propagate: expectedFingerprint is not null);
    }

    public async Task RefreshAsync(bool preservePlayback = false)
    {
        string? progressError = null;
        try
        {
            await RunAsync(async () =>
            {
                await EnsureProgressLoadedAsync();
                await SaveProgressAsync();
            }, showBusy: false, propagate: true);
        }
        catch (Exception ex) { progressError = $"读取或保存学习记录失败：{ex.Message}"; }
        try
        {
            var id = SelectedLesson?.Id;
            var loaded = await _library.LoadIndexAsync();
            if (preservePlayback) _clearingSelection = true;
            try { Lessons.Clear(); foreach (var lesson in loaded.Lessons) Lessons.Add(new(lesson)); SelectedLesson = Lessons.FirstOrDefault(x => x.Id == id); }
            finally { _clearingSelection = false; }
            if (!preservePlayback) await CurrentLoad;
            if (loaded.Issues.Count > 0) Status = $"{loaded.Issues.Count} 个课程无法读取";
            if (progressError is not null) Status = progressError;
        }
        catch (Exception ex) { Status = $"读取课库失败：{ex.Message}"; }
    }
    public Task<IlpManifest> ReadManifestAsync(string file) => _importer.PreviewManifestAsync(file);

    internal async Task OpenIlpFromFileAsync(string file)
    {
        IL.Core.Management.ManagedRuntime.Require("importIlp");
        await PauseAsync(propagate: true);
        var manifest = await ReadManifestAsync(file);
        var existing = Lessons.FirstOrDefault(item => item.Id == manifest.PackageUuid);
        if (existing is not null && existing.Lesson.Manifest.PackageVersion == manifest.PackageVersion &&
            !ManifestDiffers(existing.Lesson.Manifest, manifest))
        {
            await OpenLessonAsync(existing);
            if (_lesson?.Id != existing.Id) throw new IOException(Status);
            return;
        }
        await ImportAndOpenAsync(file, replace: existing is not null, title: null, replacingLessonId: existing?.Id);
    }

    internal static bool ManifestDiffers(IlpManifest local, IlpManifest incoming) =>
        local.AudioSha256 != incoming.AudioSha256 || local.TranscriptSha256 != incoming.TranscriptSha256 || local.Title != incoming.Title ||
        local.Duration != incoming.Duration || local.AudioPath != incoming.AudioPath || local.FormatVersion != incoming.FormatVersion ||
        local.CreatorMachine != incoming.CreatorMachine || local.CreatorAgent != incoming.CreatorAgent ||
        !System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.JsonSerializer.SerializeToNode(local.Exercises), System.Text.Json.JsonSerializer.SerializeToNode(incoming.Exercises));

    public async Task ExportLessonAsync(string id, string output)
    {
        IL.Core.Management.ManagedRuntime.Require("export");
        using var measurement = InteractionPerformance.Measure("library.export");
        var lesson = await _library.LoadByIdAsync(id) ?? throw new IOException("课程文件缺失或完整性校验失败");
        await new IlpLibraryExporter().ExportAsync(lesson, output);
    }
    public async Task ImportAsync(string file, bool replace = false, string? title = null)
    {
        try
        {
            IL.Core.Management.ManagedRuntime.Require("importIlp");
            await ImportAndOpenAsync(file, replace, title, replacingLessonId: null);
        }
        catch (Exception ex) { Status = $"导入失败：{ex.Message}"; }
    }

    private async Task ImportAndOpenAsync(string file, bool replace, string? title, string? replacingLessonId)
    {
        ImportedLesson? imported = null;
        await RunAsync(async () =>
        {
            if (replacingLessonId is not null && _lesson?.Id == replacingLessonId && _playerSource is not null)
            {
                _switching = true;
                try
                {
                    await _player!.SetLoopAsync(null, null);
                    await _player.StopAsync();
                    _playerSource = null;
                    IsPlaying = false;
                }
                finally { _switching = false; }
            }
            imported = await Task.Run(() => _importer.ImportFileAsync(file, replace, title));
        }, propagate: true);
        if (imported is null) return;
        await RefreshAsync(preservePlayback: true);
        var item = Lessons.FirstOrDefault(x => x.Id == imported.Id) ?? throw new IOException("无法从课库读取已导入的课程");
        await OpenLessonAsync(item);
        if (!ReferenceEquals(SelectedLesson, item) || _lesson?.Id != item.Id) throw new IOException(Status);
    }
    public Task OpenAudioAsync(string file) => RunAsync(async () =>
    {
        IL.Core.Management.ManagedRuntime.Require("importAudio");
        await CloseMediaAsync();
        ClearSelectedLesson();
        _audioPath = file;
        Title = Path.GetFileNameWithoutExtension(file);
        await EnsurePlayerLoadedAsync();
        DurationSeconds = _player!.Duration.TotalSeconds;
        UpdatePosition(TimeSpan.Zero);
        OnPropertyChanged(nameof(CanPlay));
        Status = "音频已打开";
        OnPropertyChanged(nameof(HasMedia)); OnPropertyChanged(nameof(HasTranscript));
    });

    public Task ReturnHomeAsync() => RunAsync(async () =>
    {
        await CloseMediaAsync();
        ClearSelectedLesson();
        Title = "精听";
        Status = "选择课程或导入精听包";
    });

    public void DismissReturnCue()
    {
        _returnCue = null; OnPropertyChanged(nameof(CanReturn));
    }

    private void ClearSelectedLesson()
    {
        _clearingSelection = true;
        try { SelectedLesson = null; }
        finally { _clearingSelection = false; }
    }

    public Task OpenLessonAsync(LessonListItem item)
    {
        if (ReferenceEquals(SelectedLesson, item)) SelectLesson(item);
        else SelectedLesson = item;
        return CurrentLoad;
    }

    public Task OpenCloudCopyAsync(LessonListItem item, string expectedFingerprint)
    {
        _clearingSelection = true;
        try { SelectedLesson = item; }
        finally { _clearingSelection = false; }
        SelectLesson(item, expectedFingerprint);
        return CurrentLoad;
    }

    public Task JumpMaterialAsync(LessonMaterial material)
    {
        var index = material.LeadInCueIndexes.FirstOrDefault(material.CueIndexes.FirstOrDefault(-1));
        return index >= 0 && index < Cues.Count ? JumpCueCommand.ExecuteAsync(Cues[index]) : Task.CompletedTask;
    }

    public Task PlaySelectedCueAsync(CueRow row, bool pauseAfterSentence) => RunAsync(async () =>
    {
        if (!Cues.Contains(row)) return;
        SingleSentenceLoop = false;
        await SeekCoreAsync(PlaybackNavigation.CueNavigationPosition(row.Cue), row.Index);
        if (pauseAfterSentence) _repeatEnd = row.Cue.End;
        await EnsurePlayerLoadedAsync();
        await _player!.PlayAsync(); IsPlaying = _player.IsPlaying;
        _returnCue = null; OnPropertyChanged(nameof(CanReturn));
    });

    [RelayCommand] private Task TogglePlaybackAsync() => RunAsync(async () =>
    {
        if (_audioPath is null) return;
        ++_playbackEpoch;
        _repeatEnd = null;
        await EnsurePlayerLoadedAsync();
        if (_player!.IsPlaying)
        {
            await _player.PauseAsync();
            IsPlaying = false;
            await SaveProgressAsync();
        }
        else
        {
            IL.Core.Management.ManagedRuntime.Require("playback");
            if (PositionSeconds >= DurationSeconds) await SeekCoreAsync(TimeSpan.Zero);
            if (SingleSentenceLoop && ActiveCue is { } cue && (PositionSeconds < cue.Cue.Start.TotalSeconds || PositionSeconds >= cue.Cue.End.TotalSeconds))
                await SeekCoreAsync(PlaybackNavigation.CueSeekPosition(cue.Cue), cue.Index);
            await _player.PlayAsync();
            IsPlaying = _player.IsPlaying;
            _returnCue = null; OnPropertyChanged(nameof(CanReturn));
        }
    }, showBusy: _playerSource != _audioPath);
    [RelayCommand] private Task PreviousCueAsync() => StepCueAsync(-1);
    [RelayCommand] private Task NextCueAsync() => StepCueAsync(1);
    private Task StepCueAsync(int delta) => RunAsync(async () =>
    {
        if (ActiveCue is null || Cues.Count == 0) return;
        var row = Cues[Math.Clamp(ActiveCue.Index + delta, 0, Cues.Count - 1)];
        await SeekCoreAsync(PlaybackNavigation.CueNavigationPosition(row.Cue), row.Index);
    });
    [RelayCommand] private Task JumpCueAsync(CueRow? row) => RunAsync(async () =>
    {
        if (row is null || !Cues.Contains(row)) return;
        if (!IsPlaying && ActiveCue is not null) { _returnCue ??= ActiveCue.Index; OnPropertyChanged(nameof(CanReturn)); }
        await SeekCoreAsync(PlaybackNavigation.CueNavigationPosition(row.Cue), row.Index);
    });
    [RelayCommand] private Task ReturnCueAsync() => RunAsync(async () =>
    {
        var index = _returnCue;
        _returnCue = null; OnPropertyChanged(nameof(CanReturn));
        if (index is { } i && i < Cues.Count) await SeekCoreAsync(PlaybackNavigation.CueNavigationPosition(Cues[i].Cue), i);
    });
    [RelayCommand] private Task PreviousQuestionAsync() => StepQuestionAsync(-1);
    [RelayCommand] private Task NextQuestionAsync() => StepQuestionAsync(1);
    private Task StepQuestionAsync(int delta) => RunAsync(async () =>
    {
        var materials = _lesson?.Manifest.Exercises.EffectiveMaterials.Where(m => m.QuestionIds.Count > 0 && m.CueIndexes.Count > 0).ToArray() ?? [];
        if (materials.Length == 0) return;
        var index = Array.FindIndex(materials, m => m.CueIndexes.Contains(ActiveCue?.Index ?? -1) || m.LeadInCueIndexes.Contains(ActiveCue?.Index ?? -1));
        var target = index >= 0 ? Math.Clamp(index + delta, 0, materials.Length - 1) : delta >= 0 ? 0 : materials.Length - 1;
        var material = materials[target];
        var cue = material.LeadInCueIndexes.FirstOrDefault(material.CueIndexes[0]);
        if (cue >= 0 && cue < Cues.Count) await SeekCoreAsync(PlaybackNavigation.CueNavigationPosition(Cues[cue].Cue), cue);
    });
    [RelayCommand] private Task RepeatSentenceAsync() => RunAsync(async () =>
    {
        if (ActiveCue is not { } row) return;
        SingleSentenceLoop = false;
        await SeekCoreAsync(PlaybackNavigation.CueNavigationPosition(row.Cue), row.Index);
        _repeatEnd = row.Cue.End;
        await EnsurePlayerLoadedAsync();
        await _player!.PlayAsync(); IsPlaying = _player.IsPlaying;
    });
    public Task SeekAsync(double seconds) => RunAsync(async () =>
    {
        if (_audioPath is not null && double.IsFinite(seconds)) await SeekCoreAsync(TimeSpan.FromSeconds(seconds));
    });
    [RelayCommand] private Task ToggleLoopAsync() => RunAsync(async () =>
    {
        SingleSentenceLoop = !SingleSentenceLoop && ActiveCue is not null;
        await ConfigureLoopAsync();
    });
    partial void OnSingleSentenceLoopChanged(bool value) => _ = RunAsync(ConfigureLoopAsync, showBusy: false);
    partial void OnPlaybackRateChanged(double value)
    {
        try { if (_player is not null) _player.PlaybackRate = value; }
        catch (Exception ex) { Status = ex.Message; }
    }
    partial void OnVolumeChanged(double value)
    {
        try { if (_player is not null) _player.Volume = value; }
        catch (Exception ex) { Status = ex.Message; }
    }
    partial void OnShowSubtitlesChanged(bool value) => PresentationChanged?.Invoke();
    partial void OnShowAllClozeChanged(bool value) => PresentationChanged?.Invoke();
    partial void OnActiveCueChanged(CueRow? value)
    {
        var previousMaterial = Questions.FirstOrDefault()?.MaterialId;
        var material = _lesson?.Manifest.Exercises.MaterialForCue(value?.Index ?? -1);
        if (previousMaterial == material?.Id && Questions.Count > 0) return;
        Questions.Clear();
        if (material is not null)
            foreach (var question in _lesson!.Manifest.Exercises.QuestionsForMaterial(material)) Questions.Add(question);
        RevealAnswer = false;
    }
    public bool IsClozeHidden(int cue, int word)
    {
        var material = _lesson?.Manifest.Exercises.MaterialForCue(cue);
        var show = material is not null && _revealedMaterials.Contains(material.Id) || ShowAllCloze && !(material is not null && _hiddenMaterials.Contains(material.Id));
        return _lesson?.Manifest.Exercises.ClozeWordIndexes.GetValueOrDefault(cue)?.Contains(word) == true && !show && !_revealed.Contains($"{cue}:{word}");
    }
    public async Task ToggleClozeAsync(int cue, int word)
    {
        if (_lesson?.Manifest.Exercises.ClozeWordIndexes.GetValueOrDefault(cue)?.Contains(word) != true) return;
        var key = $"{cue}:{word}";
        if (!_revealed.Add(key)) _revealed.Remove(key);
        PresentationChanged?.Invoke();
        await RunAsync(SaveProgressAsync);
    }
    public void ToggleMaterialCloze()
    {
        var material = _lesson?.Manifest.Exercises.MaterialForCue(ActiveCue?.Index ?? -1);
        if (material is null) return;
        if (ShowAllCloze) { if (!_hiddenMaterials.Add(material.Id)) _hiddenMaterials.Remove(material.Id); }
        else { if (!_revealedMaterials.Add(material.Id)) _revealedMaterials.Remove(material.Id); }
        PresentationChanged?.Invoke();
    }
    public Task PauseAsync() => PauseAsync(propagate: false);

    private Task PauseAsync(bool propagate) => RunAsync(async () =>
    {
        ++_playbackEpoch;
        await PauseCoreAsync();
    }, propagate: propagate);
    private async Task PauseCoreAsync()
    {
        if (_playerSource is not null) await _player!.PauseAsync();
        IsPlaying = false; await SaveProgressAsync();
    }
    private Task PauseSentenceAsync(int epoch) => RunAsync(async () =>
    {
        if (epoch != _playbackEpoch) return;
        ++_playbackEpoch;
        await PauseCoreAsync();
    }, showBusy: false);
    public async Task RemoveSelectedAsync()
    {
        var selected = SelectedLesson;
        if (selected is null) return;
        await RunAsync(async () =>
        {
            await EnsureProgressLoadedAsync();
            await CloseMediaAsync();
            await _library.RemoveAsync(selected.Id);
            _progress.Remove(selected.Id);
            await _progressStore.SaveAsync(_progress);
        });
        SelectedLesson = null; await RefreshAsync();
    }
    public async Task RemoveByIdAsync(string id)
    {
        await RunAsync(async () =>
        {
            await EnsureProgressLoadedAsync();
            if (_lesson?.Id == id) await CloseMediaAsync();
            await _library.RemoveAsync(id);
            _progress.Remove(id);
            await _progressStore.SaveAsync(_progress);
        });
        await RefreshAsync();
    }
    private async Task SeekCoreAsync(TimeSpan target, int? index = null)
    {
        IL.Core.Management.ManagedRuntime.Require("playback");
        ++_playbackEpoch;
        _repeatEnd = null; _preroll = index;
        UpdatePosition(target);
        NavigationRequested?.Invoke();
        if (_playerSource is not null) await _player!.SeekAsync(TimeSpan.FromSeconds(PositionSeconds));
        await ConfigureLoopAsync();
        await SaveProgressAsync();
    }
    private Task ConfigureLoopAsync() => _playerSource is null ? Task.CompletedTask : SingleSentenceLoop && ActiveCue is { } row
        ? _player!.SetLoopAsync(PlaybackNavigation.CueSeekPosition(row.Cue), row.Cue.End) : _player!.SetLoopAsync(null, null);
    private async Task EnsurePlayerLoadedAsync()
    {
        IL.Core.Management.ManagedRuntime.Require("playback");
        if (_audioPath is null) throw new InvalidOperationException("请先选择课程");
        if (_playerSource == _audioPath) return;
        _switching = true;
        try
        {
            if (_player is null) { _player = await Task.Run(_factory); _player.StateChanged += OnPlayerChanged; }
            await _player.OpenAsync(_audioPath);
            _playerSource = _audioPath;
            // ILP navigation uses the package timeline, including its declared duration.
            if (_lesson is null && _player.Duration > TimeSpan.Zero) DurationSeconds = _player.Duration.TotalSeconds;
            await _player.SeekAsync(TimeSpan.FromSeconds(PositionSeconds));
            _player.PlaybackRate = PlaybackRate; _player.Volume = Volume;
            await ConfigureLoopAsync();
        }
        finally { _switching = false; }
    }
    private void OnPlayerChanged(object? sender, EventArgs args)
    {
        if (_disposed || _switching || !ReferenceEquals(sender, _player) || Interlocked.Exchange(ref _playerUpdatePending, 1) != 0) return;
        var source = _playerSource;
        var generation = _generation;
        _dispatch(() =>
        {
            Interlocked.Exchange(ref _playerUpdatePending, 0);
            if (generation != _generation || source != _playerSource) return;
            if (_disposed || _switching || _playerSource is null) return;
            IsPlaying = _player!.IsPlaying;
            UpdatePosition(_player.Position);
            if (_player.ErrorMessage is { } error) Status = error;
            if (_repeatEnd is { } end && _player.Position >= end)
            {
                _repeatEnd = null; _ = PauseSentenceAsync(_playbackEpoch);
            }
            if (!_progressSavePending && DateTimeOffset.UtcNow - _lastProgressSave >= TimeSpan.FromSeconds(5)) _ = SaveProgressInBackgroundAsync();
        });
    }
    private async Task SaveProgressInBackgroundAsync()
    {
        _progressSavePending = true;
        try { await SaveProgressAsync(); }
        catch (Exception ex) when (!_disposed) { Status = ex.Message; }
        finally { _progressSavePending = false; }
    }
    private void UpdatePosition(TimeSpan position)
    {
        PositionSeconds = Math.Clamp(position.TotalSeconds, 0, DurationSeconds);
        if (!IsScrubbing) SeekPositionSeconds = PositionSeconds;
        if (_preroll is { } i && i < Cues.Count && position >= Cues[i].Cue.Start) _preroll = null;
        var active = _preroll ?? PlaybackNavigation.ActiveCueIndexForPosition(_lesson?.Cues ?? [], position);
        ActiveCue = active >= 0 && active < Cues.Count ? Cues[active] : null;
    }
    private async Task EnsureProgressLoadedAsync()
    {
        if (_progressLoaded) return;
        _progress = await _progressStore.LoadAsync();
        _progressLoaded = true;
    }

    private async Task SaveProgressAsync()
    {
        if (_lesson is not { } lesson) return;
        var lessonId = lesson.Id;
        var positionMs = (long)(PositionSeconds * 1000);
        var revealed = _revealed.ToHashSet();
        _lastProgressSave = DateTimeOffset.UtcNow;
        await _progressLock.WaitAsync();
        try
        {
            var previous = _progress.GetValueOrDefault(lessonId);
            _progress[lessonId] = new(lessonId, positionMs, DateTimeOffset.Now, revealed)
            { SelectedAnswers = previous?.SelectedAnswers ?? new Dictionary<string, int>(), RevealedAnswers = previous?.RevealedAnswers ?? new HashSet<string>() };
            await _progressStore.SaveAsync(new Dictionary<string, LessonProgress>(_progress));
        }
        finally { _progressLock.Release(); }
    }
    public Task SaveAnswerStateAsync(string lessonId, string questionId, int? selected = null, bool? revealed = null) => RunAsync(async () =>
    {
        if (_lesson?.Id != lessonId) return;
        var question = _lesson.Manifest.Exercises.Questions.FirstOrDefault(q => q.Id == questionId);
        if (question is null || selected is int value && (value < 0 || value >= question.Options.Count)) return;
        var previous = _progress.GetValueOrDefault(lessonId) ?? new(lessonId, 0, null, new HashSet<string>());
        var answers = new Dictionary<string, int>(previous.SelectedAnswers); var shown = previous.RevealedAnswers.ToHashSet();
        if (selected is int index) answers[questionId] = index;
        if (revealed is true) shown.Add(questionId); else if (revealed is false) shown.Remove(questionId);
        _progress[lessonId] = previous with { SelectedAnswers = answers, RevealedAnswers = shown };
        await SaveProgressAsync();
    });
    private async Task CloseMediaAsync(bool saveProgress = true)
    {
        ++_playbackEpoch;
        if (saveProgress) await SaveProgressAsync();
        _switching = true;
        try
        {
            if (_playerSource is not null) { await _player!.SetLoopAsync(null, null); await _player.StopAsync(); }
            _playerSource = _audioPath = null; _lesson = null; _preroll = _returnCue = null; _repeatEnd = null;
            Cues.Clear(); Questions.Clear(); ActiveCue = null;
            SingleSentenceLoop = IsPlaying = false;
            ShowSubtitles = true; ShowAllCloze = false;
            _revealedMaterials.Clear(); _hiddenMaterials.Clear();
            PositionSeconds = SeekPositionSeconds = DurationSeconds = 0;
            OnPropertyChanged(nameof(CanPlay)); OnPropertyChanged(nameof(CanReturn));
            OnPropertyChanged(nameof(HasMedia)); OnPropertyChanged(nameof(HasTranscript));
        }
        finally { _switching = false; }
    }
    private async Task RunAsync(Func<Task> operation, [System.Runtime.CompilerServices.CallerMemberName] string operationName = "", bool showBusy = true, bool propagate = false)
    {
        using var measurement = InteractionPerformance.Measure("player." + operationName);
        await _operations.WaitAsync();
        try { if (!_disposed) { if (showBusy) IsBusy = true; await operation(); } }
        catch (Exception ex) when (!propagate) { Status = ex.Message; }
        finally { if (showBusy) IsBusy = false; _operations.Release(); }
    }
    private static string FormatTime(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"mm\:ss");
    public async ValueTask DisposeAsync()
    {
        await _operations.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            if (_player is not null) _player.StateChanged -= OnPlayerChanged;
            await SaveProgressAsync();
            if (_player is not null) await _player.DisposeAsync();
        }
        finally { _operations.Release(); }
    }
}
