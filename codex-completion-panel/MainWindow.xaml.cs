using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;

namespace CompletionPanel;

public partial class MainWindow : Window
{
    private readonly CodexStore store = new(CodexStore.DefaultHome);
    private readonly ObservableCollection<ChatRow> rows = new();
    private readonly Dictionary<string, ChatRow> byId = new(StringComparer.Ordinal);
    private readonly ObservableCollection<ActivityRow> activity = new();
    private readonly HashSet<string> selected = new(StringComparer.Ordinal);
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly string settingsPath = Path.Combine(AppContext.BaseDirectory, "panel-settings.json");
    private readonly ICollectionView view;
    private readonly NotificationAudio audio;
    private CompletionMonitor? monitor;
    private CodexStore.Watch? watch;
    private DateTimeOffset? resumeMonitoringFrom = (Application.Current as App)?.ResumeMonitoringFrom;
    private DateTimeOffset lastCatalogAttempt;
    private string musicPath = "";
    private string catalogError = "";
    private string monitorError = "";
    private string settingsError = "";
    private bool hasCatalog;
    private bool settingsDirty;
    private bool reading;
    private bool starting;
    private bool startCancelled;
    private bool closing;
    private bool ready;
    private bool panelStarted;
    private bool background;
    private bool pickingMusic;

    public MainWindow()
    {
        InitializeComponent();
        audio = new(message => AudioState.Text = message, playing => StopMusicButton.IsEnabled = playing);
        view = CollectionViewSource.GetDefaultView(rows);
        view.Filter = MatchesFilter;
        view.SortDescriptions.Add(new SortDescription(nameof(ChatRow.UpdatedAt), ListSortDirection.Descending));
        Chats.ItemsSource = view;
        Activity.ItemsSource = activity;

        LoadSettings();
        ready = true;
        SyncAudioOptions();
        UpdateControls();

        Loaded += async (_, _) => await StartPanel();
        timer.Tick += async (_, _) => await Poll();
        Closing += (_, args) =>
        {
            if (background)
            {
                args.Cancel = true;
                SaveSettings();
                Hide();
                return;
            }
            closing = true;
            timer.Stop();
            audio.Stop();
            SaveSettings();
        };
    }

    internal Task StartPanel()
    {
        if (panelStarted)
            return Task.CompletedTask;
        panelStarted = true;
        timer.Start();
        return Poll(forceCatalog: true);
    }

    internal void EnableBackground()
    {
        background = true;
        UpdateControls();
    }

    private async Task Poll(bool forceCatalog = false)
    {
        if (reading || closing)
            return;

        reading = true;
        try
        {
            SaveSettings();
            if (forceCatalog || DateTimeOffset.UtcNow - lastCatalogAttempt >= TimeSpan.FromSeconds(12))
            {
                lastCatalogAttempt = DateTimeOffset.UtcNow;
                RefreshButton.IsEnabled = false;
                try
                {
                    var catalog = await Task.Run(store.Chats);
                    if (closing)
                        return;
                    UpdateCatalog(catalog);
                    hasCatalog = true;
                    catalogError = "";
                }
                catch (IOException exception)
                {
                    catalogError = "无法读取本机 Codex 对话，正在重试。 " + exception.Message;
                }
                finally
                {
                    RefreshButton.IsEnabled = true;
                }
            }

            if (monitor is { } current && watch is { } watching && !closing)
            {
                try
                {
                    var progress = await Task.Run(watching.Progress);
                    if (!closing && ReferenceEquals(current, monitor))
                    {
                        monitorError = "";
                        ApplyProgress(current, progress);
                    }
                }
                catch (IOException exception)
                {
                    if (ReferenceEquals(current, monitor))
                        monitorError = "监控读取暂时失败，正在重试。 " + exception.Message;
                }
            }

            if (hasCatalog && !closing && resumeMonitoringFrom is { } resumeFrom)
            {
                resumeMonitoringFrom = null;
                await StartMonitoring(resumeFrom);
            }
        }
        finally
        {
            reading = false;
            if (!closing)
                UpdateControls();
        }
    }

    private async void ToggleMonitor(object sender, RoutedEventArgs e)
    {
        if (monitor is not null)
            StopMonitoring();
        else
            await StartMonitoring();
    }

    private void StopMonitoring()
    {
        startCancelled = starting;
        monitor = null;
        watch = null;
        monitorError = "";
        StopPlayback();
        UpdateControls();
    }

    private void StopPlayback()
    {
        audio.Stop();
        AudioState.Text = "";
    }

    private string? SetPanelSelection(string? id, bool? value)
    {
        if (monitor is not null || starting)
            return "请先停止监控，再修改对话选择。";
        if (id is null || value is null || !byId.TryGetValue(id, out var row) || !row.Available)
            return "这条对话已不可用。";
        row.Selected = value.Value;
        return null;
    }

    internal async Task<PanelResponse> HandlePanelRequest(PanelRequest request)
    {
        if (request.Method == "show")
        {
            Show();
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Activate();
            return new PanelResponse(null);
        }

        if (!background)
            EnableBackground();
        string? error = null;
        switch (request.Method)
        {
            case "state":
                break;
            case "refresh":
                await Poll(forceCatalog: true);
                break;
            case "select":
                error = SetPanelSelection(request.Id, request.Selected);
                break;
            case "music":
                _ = Dispatcher.BeginInvoke(new Action(ChooseLocalMusic));
                break;
            case "volume" when request.Value is double value && double.IsFinite(value):
                Volume.Value = Math.Clamp(value, 0, 100);
                break;
            case "loop" when request.Enabled is bool enabled:
                LoopMusic.IsChecked = enabled;
                break;
            case "preview" when File.Exists(musicPath):
                audio.Preview(musicPath);
                break;
            case "silence":
                StopPlayback();
                break;
            case "start":
                if (!MonitorButton.IsEnabled)
                    error = "请选择至少一个对话和一首本地音乐。";
                else
                    await StartMonitoring();
                break;
            case "stop":
                StopMonitoring();
                break;
            default:
                error = "这个操作目前不可用。";
                break;
        }
        SaveSettings();
        return new PanelResponse(CurrentSnapshot(), error);
    }

    private PanelSnapshot CurrentSnapshot() => new(
        hasCatalog, MonitorState.Text, monitor is not null, starting, MonitorButton.IsEnabled,
        MusicFileName.Text, AudioState.Text, PreviewButton.IsEnabled, pickingMusic, StopMusicButton.IsEnabled,
        Volume.Value, LoopMusic.IsChecked == true,
        string.Join("  ", new[] { monitorError, catalogError, settingsError }.Where(message => message.Length != 0)),
        rows.Where(row => row.Available).OrderByDescending(row => row.UpdatedAt)
            .Select(row => new PanelChat(row.Id, row.Title, row.ProjectLine, row.Status, row.Running, row.Selected)).ToArray(),
        activity.Select(item => new PanelActivity(item.Title, item.Detail)).ToArray());

    private async Task StartMonitoring(DateTimeOffset? resumeFrom = null)
    {
        if (starting || monitor is not null)
            return;

        var ids = rows.Where(row => row.Available && row.Selected).Select(row => row.Id).ToArray();
        if (ids.Length == 0 || !File.Exists(musicPath))
            return;

        starting = true;
        startCancelled = false;
        UpdateControls();
        try
        {
            var began = resumeFrom ?? DateTimeOffset.UtcNow;
            var replay = resumeFrom.HasValue;
            var (watching, baseline) = await Task.Run(() =>
            {
                var prepared = store.StartWatch(ids, began, replay);
                return (prepared, prepared.Progress());
            });
            if (closing || startCancelled)
                return;
            watch = watching;
            monitor = new CompletionMonitor(began, replay ? [] : baseline);
            monitorError = "";
            ApplyProgress(monitor, baseline);
        }
        catch (IOException exception)
        {
            monitorError = "无法开始监控。 " + exception.Message;
        }
        finally
        {
            starting = false;
            UpdateControls();
        }
    }

    private void ApplyProgress(CompletionMonitor current, IReadOnlyList<ChatProgress> progress)
    {
        var runningChanged = false;
        foreach (var item in progress)
        {
            if (!byId.TryGetValue(item.Id, out var row) || !row.Available)
                continue;

            var wasRunning = row.Running;
            row.SetStatus(item.Status);
            runningChanged |= wasRunning != row.Running;
        }

        if (runningChanged && OnlyRunning.IsChecked == true)
            RefreshFilter();

        foreach (var completion in current.Observe(progress))
        {
            var title = byId.GetValueOrDefault(completion.ChatId)?.Title ?? completion.ChatId;
            activity.Insert(0, new ActivityRow(title, $"{completion.Time.ToLocalTime():HH:mm:ss}  ·  {completion.Kind}"));
            if (activity.Count > 30)
                activity.RemoveAt(30);
            EmptyActivity.Visibility = Visibility.Collapsed;
            audio.Notify(musicPath);
        }
    }

    private void UpdateCatalog(IReadOnlyList<Chat> catalog)
    {
        var activeIds = new HashSet<string>(StringComparer.Ordinal);
        var existingChanged = false;
        foreach (var chat in catalog)
        {
            activeIds.Add(chat.Id);
            if (byId.TryGetValue(chat.Id, out var existing))
            {
                existingChanged |= existing.Update(chat);
                continue;
            }

            var row = new ChatRow(chat, selected.Contains(chat.Id));
            row.PropertyChanged += RowChanged;
            rows.Add(row);
            byId.Add(chat.Id, row);
        }

        foreach (var row in rows.Where(row => !activeIds.Contains(row.Id)).ToArray())
        {
            if (row.Selected)
            {
                existingChanged |= row.Available;
                row.MarkUnavailable();
                continue;
            }
            rows.Remove(row);
            byId.Remove(row.Id);
        }

        if (existingChanged)
            RefreshFilter();
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ChatRow.Selected) || sender is not ChatRow row)
            return;

        if (row.Selected)
            selected.Add(row.Id);
        else
            selected.Remove(row.Id);
        settingsDirty = true;
        if (OnlySelected.IsChecked == true)
            RefreshFilter();
        UpdateControls();
    }

    private void UpdateControls()
    {
        var watching = monitor is not null;
        var available = rows.Count(row => row.Selected && row.Available);
        var canSelect = !watching && !starting;
        foreach (var row in rows)
            row.SetCanSelect(canSelect);

        MonitorButton.Content = watching ? "停止监控" : "开始监控";
        MonitorButton.IsEnabled = watching || (!starting && available > 0 && File.Exists(musicPath));
        MonitorState.Text = watching ? $"正在监控 {watch!.Count} 个对话" :
            starting ? "正在开始监控…" :
            available > 0 ? $"已选 {available} 个对话" : "尚未选择要监控的对话";
        EmptyActivityText.Text = watching ? "等待所选对话完成" : "暂无完成记录";
        SourceState.Text = string.Join("  ", new[] { monitorError, catalogError, settingsError }
            .Where(message => message.Length != 0));
        if (SourceState.Text.Length == 0)
            SourceState.Text = !hasCatalog ? "正在连接本机 Codex 对话记录…" :
                background ? "关闭窗口后仍会继续监控。" : "面板最小化后仍会继续监控。";
        UpdateEmptyList();
    }

    private bool MatchesFilter(object item)
    {
        var row = (ChatRow)item;
        if ((OnlySelected.IsChecked == true && !row.Selected) || (OnlyRunning.IsChecked == true && !row.Running))
            return false;

        var term = Search.Text.Trim();
        return term.Length == 0 ||
            row.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            row.Folder.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            row.Id.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private void RefreshFilter()
    {
        view.Refresh();
        UpdateEmptyList();
    }

    private void UpdateEmptyList()
    {
        EmptyList.Visibility = view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        EmptyList.Text = catalogError.Length > 0 ? "暂时无法读取对话" :
            !hasCatalog ? "正在读取本机对话…" :
            rows.Count == 0 ? "暂无本机对话" : "没有符合条件的对话";
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (ready)
            RefreshFilter();
    }

    private async void RefreshChats(object sender, RoutedEventArgs e) => await Poll(forceCatalog: true);

    private void ChooseMusic(object sender, RoutedEventArgs e) => ChooseLocalMusic();

    private void ChooseLocalMusic()
    {
        if (pickingMusic)
            return;

        var dialog = new OpenFileDialog
        {
            Title = "选择提醒音乐",
            Filter = "音乐文件 (*.mp3;*.wav;*.m4a;*.wma;*.aac;*.flac)|*.mp3;*.wav;*.m4a;*.wma;*.aac;*.flac|所有文件 (*.*)|*.*",
            CheckFileExists = true
        };
        pickingMusic = true;
        try
        {
            if ((IsVisible ? dialog.ShowDialog(this) : ShowBackgroundMusicDialog(dialog)) != true)
                return;

            StopPlayback();
            musicPath = dialog.FileName;
            settingsDirty = true;
            SyncAudioOptions();
            UpdateControls();
        }
        finally
        {
            pickingMusic = false;
        }
    }

    private static bool? ShowBackgroundMusicDialog(OpenFileDialog dialog)
    {
        var owner = new Window
        {
            Title = "完工提醒 · 本地选曲",
            Width = 268,
            Height = 92,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.SingleBorderWindow,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowInTaskbar = true,
            Topmost = true,
            Content = new System.Windows.Controls.TextBlock
            {
                Text = "选择提醒音乐",
                Margin = new Thickness(18),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        owner.Show();
        owner.Activate();
        try
        {
            return dialog.ShowDialog(owner);
        }
        finally
        {
            owner.Close();
        }
    }

    private void PreviewMusic(object sender, RoutedEventArgs e)
    {
        audio.Preview(musicPath);
    }

    private void StopMusic(object sender, RoutedEventArgs e) => StopPlayback();

    private void SyncAudioOptions()
    {
        MusicFileName.Text = musicPath.Length == 0 ? "还未选择音乐" : Path.GetFileName(musicPath);
        MusicFileName.ToolTip = musicPath;
        PreviewButton.IsEnabled = File.Exists(musicPath);
        if (musicPath.Length > 0 && !PreviewButton.IsEnabled)
            AudioState.Text = "音乐文件已移动或删除，请重新选择。";
        VolumeLabel.Text = $"{Volume.Value:0}%";
        audio.Volume = Volume.Value / 100;
        audio.Repeat = LoopMusic.IsChecked == true;
    }

    private void ChangeVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready)
            return;
        VolumeLabel.Text = $"{e.NewValue:0}%";
        audio.Volume = e.NewValue / 100;
        settingsDirty = true;
    }

    private void ChangeLoop(object sender, RoutedEventArgs e)
    {
        if (!ready)
            return;
        audio.Repeat = LoopMusic.IsChecked == true;
        settingsDirty = true;
    }

    private void LoadSettings()
    {
        var settings = new PanelSettings("", 70, []);
        try
        {
            if (File.Exists(settingsPath))
                settings = JsonSerializer.Deserialize<PanelSettings>(File.ReadAllText(settingsPath)) ?? settings;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            settingsError = "无法读取上次的面板设置。 " + exception.Message;
        }

        musicPath = settings.MusicPath ?? "";
        Volume.Value = Math.Clamp(settings.Volume, 0, 100);
        LoopMusic.IsChecked = settings.LoopMusic;
        selected.UnionWith(settings.SelectedIds ?? []);
    }

    private void SaveSettings()
    {
        if (!settingsDirty)
            return;

        try
        {
            var temporaryPath = settingsPath + ".tmp";
            var settings = new PanelSettings(musicPath, Volume.Value, selected.Order().ToArray(), LoopMusic.IsChecked == true);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, settingsPath, overwrite: true);
            settingsDirty = false;
            settingsError = "";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            settingsError = "无法保存面板设置。 " + exception.Message;
        }
    }

    private sealed record PanelSettings(string MusicPath, double Volume, string[] SelectedIds, bool LoopMusic = false);
    private sealed record ActivityRow(string Title, string Detail);
}

internal sealed class ChatRow(Chat chat, bool selected) : INotifyPropertyChanged
{
    private Chat chat = chat;
    private bool selected = selected;

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Id => chat.Id;
    public string Title => chat.Title;
    public string Folder => chat.Folder;
    public long UpdatedAt => chat.UpdatedAt;
    public string ProjectLine => $"{chat.Project}  ·  {chat.Updated}";
    public string Status => chat.Status;
    public bool Running => Status is "回合进行中" or "目标执行中";
    public bool CanSelect { get; private set; } = true;
    public bool Available { get; private set; } = true;

    public bool Selected
    {
        get => selected;
        set
        {
            if (selected == value)
                return;
            selected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Selected)));
        }
    }

    public bool Update(Chat value)
    {
        if (chat == value && Available)
            return false;
        chat = value;
        Available = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        return true;
    }

    public void SetStatus(string status)
    {
        if (Status == status)
            return;
        chat = chat with { Status = status };
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Running)));
    }

    public void MarkUnavailable()
    {
        Available = false;
        SetStatus("已归档或不可用");
    }

    public void SetCanSelect(bool canSelect)
    {
        if (CanSelect == canSelect)
            return;
        CanSelect = canSelect;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanSelect)));
    }
}
