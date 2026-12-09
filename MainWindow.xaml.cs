using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using H.NotifyIcon;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace AudioBridge;

/// <summary>Рядок у списку програм. Ключ вибору це назва процесу (PID змінюється при кожному запуску).</summary>
public sealed class AppItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<AppItem>? SelectionChanged;

    public string ProcessName { get; init; } = "";
    public bool Blocked { get; init; }
    public bool CanSelect => !Blocked;

    private string _title = "";
    public string Title
    {
        get => _title;
        set { if (_title == value) return; _title = value; Notify(nameof(Display)); }
    }

    private bool _attached;
    public bool Attached
    {
        get => _attached;
        set { if (_attached == value) return; _attached = value; Notify(nameof(Display)); }
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            Notify(nameof(IsSelected));
            SelectionChanged?.Invoke(this);
        }
    }

    public event Action<AppItem>? MixChanged;

    private double _volume = 1.0;
    public double Volume
    {
        get => _volume;
        set
        {
            value = Math.Clamp(value, 0.0, 1.0);
            if (_volume == value) return;
            _volume = value;
            Notify(nameof(Volume));
            MixChanged?.Invoke(this);
        }
    }

    private bool _muted;
    public bool Muted
    {
        get => _muted;
        set
        {
            if (_muted == value) return;
            _muted = value;
            Notify(nameof(Muted));
            MixChanged?.Invoke(this);
        }
    }

    private bool _solo;
    public bool Solo
    {
        get => _solo;
        set
        {
            if (_solo == value) return;
            _solo = value;
            Notify(nameof(Solo));
            MixChanged?.Invoke(this);
        }
    }

    public string Display =>
        Blocked ? $"{ProcessName} — {Title}  (ЗАБЛОКОВАНО)"
        : Attached ? $"● {ProcessName} — {Title}  [передається]"
        : $"{ProcessName} — {Title}";

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public partial class MainWindow : Window
{
    // ---- Глобальні гарячі клавіші (Win32) ----
    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const int HkStart = 9000;
    private const int HkMode = 9001;
    private const int HkMute = 9002;
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_F9 = 0x78;
    private const uint VK_F10 = 0x79;
    private const uint VK_F11 = 0x7A;

    // ---- Затримка (міняйте тут) ----
    private const int OutputLatencyMs = 30;  // буфер виводу в кабель
    private const int CaptureBufferMs = 30;  // буфер захоплення мікрофона
    private const int MicTargetMs = 30;      // мікрофон: цільова заповненість буфера (це і є додаткова затримка голосу)
    private const int MicMaxMs = 100;        // мікрофон: вище цього читач стрибає до цілі (аварійно, з crossfade)
    private const int MusicTargetMs = 80;    // музика: цільова заповненість; більший запас проти нестач (затримка музики не критична)
    private const int MusicMaxMs = 250;      // музика: аварійний пропуск вище цього
    private const int WatchIntervalSec = 3;  // як часто шукати запущені вибрані програми

    // Внутрішній формат усього ланцюга: 48 кГц, стерео, float32.
    private const int Rate = 48000;
    private static readonly WaveFormat Fmt = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);

    // ---- Автозапуск з Windows ----
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "AudioBridge";

    private sealed record RunningApp(uint Pid, string Title, DateTime Start);
    private sealed record AttachedApp(uint Pid, WasapiRecorder Recorder, SampleFifo Fifo, MixChannel Channel);

    // ---- Налаштування й списки ----
    private readonly AppSettings _appSettings = SettingsStore.Load();
    private readonly ObservableCollection<string> _blocked = new();
    private readonly HashSet<string> _selectedNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<AppItem> _apps = new();
    private readonly Dictionary<string, string> _attachErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _appVolumes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _mutedApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _soloApps = new(StringComparer.OrdinalIgnoreCase); // лише на час сесії

    // ---- Аудіо ----
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly MixSettings _settings = new();

    private WasapiRecorder? _micRecorder;
    private WasapiRecorder? _systemRecorder;
    private readonly Dictionary<string, AttachedApp> _attached = new(StringComparer.OrdinalIgnoreCase);
    private SumProvider? _musicSum;
    private DuckingMixer? _mixer;
    private WasapiPlayer? _player;

    // ---- Діагностика (Фаза 0) ----
    private SampleFifo? _micFifo, _sysFifo;
    private long _retDropEv, _retDropMs, _retStarveEv, _retStarveMs; // лічильники програм, які вже відключилися
    private DateTime _sessionStart;
    private int _diagTick;

    // ---- Стан ----
    private bool _running;
    private bool _busy;
    private bool _syncBusy;
    private bool _loading = true;
    private bool _exiting;
    private bool _startHidden;
    private bool _settingsDirty;

    private readonly DispatcherTimer _meterTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _watchTimer = new() { Interval = TimeSpan.FromSeconds(WatchIntervalSec) };
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private HwndSource? _source;

    public MainWindow()
    {
        InitializeComponent();

        // Іконка в треї. false = НЕ вмикати «режим ефективності» Windows (він сповільнює фонові програми).
        Tray.ForceCreate(false);

        // Не блокуємо вимкнення Windows, якщо хрестик налаштований «згортати в трей»
        Application.Current.SessionEnding += (_, _) => _exiting = true;

        var s = _appSettings;
        foreach (var n in s.BlockedProcesses) _blocked.Add(n);
        foreach (var n in s.SelectedProcesses)
            if (!_blocked.Contains(n, StringComparer.OrdinalIgnoreCase))
                _selectedNames.Add(n);

        foreach (var kv in s.AppVolumes) _appVolumes[kv.Key] = Math.Clamp(kv.Value, 0.0, 1.0);
        foreach (var n in s.MutedProcesses) _mutedApps.Add(n);

        BlockedList.ItemsSource = _blocked;
        AppsList.ItemsSource = _apps;

        ApplySettingsToControls();
        LoadDevices();
        RefreshApps();
        _loading = false;

        _meterTimer.Tick += OnMeterTick;
        _meterTimer.Start();
        _watchTimer.Tick += async (_, _) => await SyncAppsAsync();
        _saveTimer.Tick += (_, _) => { if (_settingsDirty) SaveNow(); };
        _saveTimer.Start();

        _startHidden = Environment.GetCommandLineArgs().Contains("--minimized") || s.StartMinimized;
        if (_startHidden) WindowState = WindowState.Minimized;

        UpdateTrayState();

        Loaded += async (_, _) =>
        {
            if (_startHidden) HideToTray();
            if (_appSettings.AutoStartStreaming) await AutoStartAsync();
        };
    }

    // ================= НАЛАШТУВАННЯ =================
    private void ApplySettingsToControls()
    {
        var s = _appSettings;

        MusicSlider.Value = s.MusicGain;
        MicSlider.Value = s.MicGain;
        DuckSlider.Value = s.DuckLevel;
        ThresholdSlider.Value = Math.Clamp(s.ThresholdDb, ThresholdSlider.Minimum, ThresholdSlider.Maximum);
        MinSoundSlider.Value = Math.Clamp(s.MinSoundMs, MinSoundSlider.Minimum, MinSoundSlider.Maximum);
        HoldSlider.Value = Math.Clamp(s.HoldMs, HoldSlider.Minimum, HoldSlider.Maximum);

        _settings.MusicGain = (float)MusicSlider.Value;
        _settings.MicGain = (float)MicSlider.Value;
        _settings.DuckLevel = (float)DuckSlider.Value;
        _settings.Threshold = DbToLinear(ThresholdSlider.Value);
        _settings.MinSoundMs = (int)MinSoundSlider.Value;
        _settings.HoldMs = (int)HoldSlider.Value;

        DenoiseModeCombo.SelectedIndex = Math.Clamp(s.DenoiseMode, 0, 2);
        DenoiseStrengthSlider.Value = Math.Clamp(s.DenoiseStrength, DenoiseStrengthSlider.Minimum, DenoiseStrengthSlider.Maximum);
        VadSlider.Value = Math.Clamp(s.VadThreshold, VadSlider.Minimum, VadSlider.Maximum);
        _settings.DenoiseMode = DenoiseModeCombo.SelectedIndex;
        _settings.DenoiseStrength = (float)DenoiseStrengthSlider.Value;
        _settings.VadThreshold = (float)VadSlider.Value;
        UpdateDenoiseUi();

        HighPassSlider.Value = Math.Clamp(s.VoiceHighPassHz, HighPassSlider.Minimum, HighPassSlider.Maximum);
        LowPassSlider.Value = Math.Clamp(s.VoiceLowPassHz, LowPassSlider.Minimum, LowPassSlider.Maximum);
        _settings.VoiceHighPassHz = (float)HighPassSlider.Value;
        _settings.VoiceLowPassHz = (float)LowPassSlider.Value;
        VoiceFilterCheck.IsChecked = s.VoiceFilterEnabled;
        LowPassCheck.IsChecked = s.VoiceLowPassEnabled;
        _settings.VoiceFilterOff = !s.VoiceFilterEnabled;
        _settings.VoiceLowPassEnabled = s.VoiceLowPassEnabled;

        int mode = Math.Clamp(s.Mode, 0, 2);
        MicOnlyRadio.IsChecked = mode == 0;
        VoiceModeRadio.IsChecked = mode == 1;
        MusicOnlyRadio.IsChecked = mode == 2;
        _settings.Mode = mode;

        SystemWideCheck.IsChecked = s.SystemWide;

        AutostartCheck.IsChecked = s.StartWithWindows;
        MinimizedCheck.IsChecked = s.StartMinimized;
        AutoStreamCheck.IsChecked = s.AutoStartStreaming;
        CloseToTrayCheck.IsChecked = s.CloseToTray;
    }

    private void CollectSettings()
    {
        var s = _appSettings;
        s.BlockedProcesses = _blocked.ToList();
        s.SelectedProcesses = _selectedNames.ToList();
        s.AppVolumes = _appVolumes.ToDictionary(kv => kv.Key, kv => kv.Value);
        s.MutedProcesses = _mutedApps.ToList();
        s.OutputDeviceId = (OutputCombo.SelectedItem as MMDevice)?.ID;
        s.MicDeviceId = (MicCombo.SelectedItem as MMDevice)?.ID;
        s.MusicGain = MusicSlider.Value;
        s.MicGain = MicSlider.Value;
        s.DuckLevel = DuckSlider.Value;
        s.ThresholdDb = ThresholdSlider.Value;
        s.MinSoundMs = (int)MinSoundSlider.Value;
        s.HoldMs = (int)HoldSlider.Value;
        s.DenoiseMode = Math.Clamp(DenoiseModeCombo.SelectedIndex, 0, 2);
        s.DenoiseStrength = DenoiseStrengthSlider.Value;
        s.VadThreshold = VadSlider.Value;
        s.VoiceHighPassHz = HighPassSlider.Value;
        s.VoiceLowPassHz = LowPassSlider.Value;
        s.VoiceFilterEnabled = VoiceFilterCheck.IsChecked == true;
        s.VoiceLowPassEnabled = LowPassCheck.IsChecked == true;
        s.Mode = CurrentMode();
        s.SystemWide = SystemWideCheck.IsChecked == true;
        // StartWithWindows, StartMinimized, AutoStartStreaming, CloseToTray оновлюються в Option_Changed
    }

    private void SaveNow()
    {
        CollectSettings();
        SettingsStore.Save(_appSettings);
        _settingsDirty = false;
    }

    private void MarkDirty()
    {
        if (_loading) return;
        _settingsDirty = true;
    }

    private static void SetAutostart(bool enable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (enable)
            key.SetValue(RunValueName, $"\"{Environment.ProcessPath ?? ""}\" --minimized");
        else
            key.DeleteValue(RunValueName, false);
    }

    // ================= ПРИСТРОЇ =================
    private void LoadDevices()
    {
        static bool Is16Ch(MMDevice d) =>
            d.FriendlyName.Contains("16ch", StringComparison.OrdinalIgnoreCase) ||
            d.FriendlyName.Contains("16 ch", StringComparison.OrdinalIgnoreCase);

        var outs = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        OutputCombo.ItemsSource = outs;
        OutputCombo.SelectedItem =
            outs.FirstOrDefault(d => d.ID == _appSettings.OutputDeviceId)
            ?? outs.FirstOrDefault(d => d.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
                                        && !Is16Ch(d))
            ?? outs.FirstOrDefault(d => d.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)
                                        && !Is16Ch(d))
            ?? outs.FirstOrDefault();

        var mics = _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
        MicCombo.ItemsSource = mics;

        MMDevice? defMic = null;
        try { defMic = mics.FirstOrDefault(m => m.ID == _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia).ID); }
        catch { }

        MicCombo.SelectedItem =
            mics.FirstOrDefault(m => m.ID == _appSettings.MicDeviceId)
            ?? defMic
            ?? mics.FirstOrDefault();
    }

    private void Device_Changed(object sender, SelectionChangedEventArgs e) => MarkDirty();

    // ================= СПИСОК ПРОГРАМ =================
    private static string ShortTitle(string title) => title.Length > 60 ? title[..60] + "…" : title;

    /// <summary>Запущені програми з вікнами: назва процесу, PID «кореня» (найстаріший), заголовок.</summary>
    private Dictionary<string, RunningApp> GetRunningApps()
    {
        var result = new Dictionary<string, RunningApp>(StringComparer.OrdinalIgnoreCase);
        int me = Environment.ProcessId;

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == me || p.MainWindowHandle == IntPtr.Zero) continue;

                string title = p.MainWindowTitle;
                if (string.IsNullOrWhiteSpace(title)) continue;

                DateTime start;
                try { start = p.StartTime; } catch { start = DateTime.MaxValue; }

                if (result.TryGetValue(p.ProcessName, out var existing) && existing.Start <= start) continue;
                result[p.ProcessName] = new RunningApp((uint)p.Id, ShortTitle(title), start);
            }
            catch
            {
                // процес міг завершитися
            }
            finally
            {
                p.Dispose();
            }
        }
        return result;
    }

    private void RefreshApps()
    {
        var running = GetRunningApps();

        // запущені + раніше вибрані (навіть якщо зараз не запущені)
        var names = new SortedSet<string>(running.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var n in _selectedNames) names.Add(n);

        _apps.Clear();
        foreach (var name in names)
        {
            bool blocked = _blocked.Contains(name, StringComparer.OrdinalIgnoreCase);
            bool isRunning = running.TryGetValue(name, out var ra);

            var item = new AppItem
            {
                ProcessName = name,
                Blocked = blocked,
                Title = isRunning && ra != null ? ra.Title : "(не запущено)"
            };
            item.IsSelected = !blocked && _selectedNames.Contains(name);
            item.Attached = _attached.ContainsKey(name);
            item.Volume = _appVolumes.TryGetValue(name, out var vol) ? vol : 1.0;
            item.Muted = _mutedApps.Contains(name);
            item.Solo = _soloApps.Contains(name);
            item.SelectionChanged += OnAppSelectionChanged;
            item.MixChanged += OnAppMixChanged;
            _apps.Add(item);
        }
    }

    private void OnAppSelectionChanged(AppItem item)
    {
        if (item.IsSelected) _selectedNames.Add(item.ProcessName);
        else _selectedNames.Remove(item.ProcessName);

        MarkDirty();
        if (_running) _ = SyncAppsAsync();
    }

    private void OnAppMixChanged(AppItem item)
    {
        string name = item.ProcessName;

        if (item.Volume >= 0.999) _appVolumes.Remove(name);
        else _appVolumes[name] = item.Volume;

        if (item.Muted) _mutedApps.Add(name); else _mutedApps.Remove(name);
        if (item.Solo) _soloApps.Add(name); else _soloApps.Remove(name);

        MarkDirty();
        if (_attached.TryGetValue(name, out var att))
            ApplyMix(att.Channel, name);
    }

    /// <summary>Переносить гучність/mute/solo програми на її канал у суматорі (змінюється плавно).</summary>
    private void ApplyMix(MixChannel channel, string name)
    {
        channel.Volume = _appVolumes.TryGetValue(name, out var v) ? (float)v : 1f;
        channel.Muted = _mutedApps.Contains(name);
        channel.Solo = _soloApps.Contains(name);
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshApps();

    // ================= ЗАБЛОКОВАНІ ПРОГРАМИ =================
    private void AddBlocked(string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name)) return;

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];

        if (_blocked.Contains(name, StringComparer.OrdinalIgnoreCase)) return;

        _blocked.Add(name);
        _selectedNames.Remove(name);
        MarkDirty();
        RefreshApps();
    }

    private void BlockAdd_Click(object sender, RoutedEventArgs e)
    {
        AddBlocked(BlockedInput.Text);
        BlockedInput.Clear();
    }

    private void BlockSelected_Click(object sender, RoutedEventArgs e)
    {
        if (AppsList.SelectedItem is AppItem app)
            AddBlocked(app.ProcessName);
        else
            StatusText.Text = "Виділіть програму у списку вище (клацніть по її назві) і натисніть кнопку ще раз.";
    }

    private void BlockRemove_Click(object sender, RoutedEventArgs e)
    {
        if (BlockedList.SelectedItem is string name)
        {
            _blocked.Remove(name);
            MarkDirty();
            RefreshApps();
        }
    }

    // ================= ГАРЯЧІ КЛАВІШІ =================
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var handle = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(handle);
        _source.AddHook(WndProc);

        const uint mods = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
        bool ok = RegisterHotKey(handle, HkStart, mods, VK_F9)
                  & RegisterHotKey(handle, HkMode, mods, VK_F10)
                  & RegisterHotKey(handle, HkMute, mods, VK_F11);
        if (!ok)
            StatusText.Text = "Увага: не всі гарячі клавіші вдалося зареєструвати (можливо, зайняті іншою програмою).";
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            switch (wParam.ToInt32())
            {
                case HkStart: Toggle(); handled = true; break;
                case HkMode: ToggleMode(); handled = true; break;
                case HkMute: MuteCheck.IsChecked = MuteCheck.IsChecked != true; handled = true; break;
            }
        }
        return IntPtr.Zero;
    }

    private int CurrentMode() => MicOnlyRadio.IsChecked == true ? 0 : MusicOnlyRadio.IsChecked == true ? 2 : 1;

    // F10: 0 → 1 → 2 → 0 ...
    private void ToggleMode()
    {
        switch ((CurrentMode() + 1) % 3)
        {
            case 0: MicOnlyRadio.IsChecked = true; break;
            case 1: VoiceModeRadio.IsChecked = true; break;
            default: MusicOnlyRadio.IsChecked = true; break;
        }
    }

    // ================= ОБРОБНИКИ UI (працюють і під час ініціалізації вікна) =================
    private void Mode_Changed(object sender, RoutedEventArgs e)
    {
        _settings.Mode = (sender as RadioButton)?.Name switch
        {
            nameof(MicOnlyRadio) => 0,
            nameof(MusicOnlyRadio) => 2,
            _ => 1
        };
        MarkDirty();
    }

    private void Mute_Changed(object sender, RoutedEventArgs e)
    {
        _settings.MicMuted = (sender as CheckBox)?.IsChecked == true;
    }

    private void Setting_Changed(object sender, RoutedEventArgs e) => MarkDirty();

    private void DenoiseMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _settings.DenoiseMode = Math.Clamp(DenoiseModeCombo.SelectedIndex, 0, 2);
        UpdateDenoiseUi();
        MarkDirty();
    }

    /// <summary>Сила діє лише в режимі 1; VAD-слайдер має сенс, коли RNNoise увімкнено (режими 1 і 2).</summary>
    private void UpdateDenoiseUi()
    {
        int m = DenoiseModeCombo.SelectedIndex;
        DenoiseStrengthSlider.IsEnabled = m == 1;
        VadSlider.IsEnabled = m != 0;
    }

    private void VoiceFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.VoiceFilterOff = VoiceFilterCheck.IsChecked != true;
        _settings.VoiceLowPassEnabled = LowPassCheck.IsChecked == true;
        MarkDirty();
    }

    private static float DbToLinear(double db) => (float)Math.Pow(10.0, db / 20.0);

    private static double LinearToDb(float lin) => lin <= 1e-6f ? -120.0 : 20.0 * Math.Log10(lin);

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        float v = (float)e.NewValue;
        switch ((sender as Slider)?.Name)
        {
            case nameof(MusicSlider): _settings.MusicGain = v; break;
            case nameof(MicSlider): _settings.MicGain = v; break;
            case nameof(DuckSlider): _settings.DuckLevel = v; break;
            case nameof(ThresholdSlider): _settings.Threshold = DbToLinear(e.NewValue); break;
            case nameof(MinSoundSlider): _settings.MinSoundMs = (int)e.NewValue; break;
            case nameof(HoldSlider): _settings.HoldMs = (int)e.NewValue; break;
            case nameof(VadSlider): _settings.VadThreshold = v; break;
            case nameof(DenoiseStrengthSlider): _settings.DenoiseStrength = v; break;
            case nameof(HighPassSlider): _settings.VoiceHighPassHz = v; break;
            case nameof(LowPassSlider): _settings.VoiceLowPassHz = v; break;
        }
        MarkDirty();
    }

    private void Option_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        _appSettings.StartWithWindows = AutostartCheck.IsChecked == true;
        _appSettings.StartMinimized = MinimizedCheck.IsChecked == true;
        _appSettings.AutoStartStreaming = AutoStreamCheck.IsChecked == true;
        _appSettings.CloseToTray = CloseToTrayCheck.IsChecked == true;

        if (ReferenceEquals(sender, AutostartCheck))
        {
            try { SetAutostart(_appSettings.StartWithWindows); }
            catch (Exception ex) { StatusText.Text = "Автозапуск: " + ex.Message; }
        }

        MarkDirty();
    }

    private void ToggleButton_Click(object sender, RoutedEventArgs e) => Toggle();

    private async void Toggle()
    {
        if (_running) Stop();
        else await StartAsync();
    }

    // ================= ТРЕЙ =================
    private void UpdateTrayState()
    {
        Tray.ToolTipText = _running ? "AudioBridge: працює" : "AudioBridge: зупинено";
        Tray.IconSource = new GeneratedIconSource
        {
            Text = "A",
            Foreground = Brushes.White,
            Background = _running ? Brushes.SeaGreen : Brushes.Gray,
            FontWeight = FontWeights.Bold,
            FontSize = 48
        };
        TrayToggleItem.Header = _running ? "Stop" : "Start";
    }

    private void HideToTray() => Hide();

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void Tray_DoubleClick(object sender, RoutedEventArgs e) => ShowFromTray();
    private void TrayShow_Click(object sender, RoutedEventArgs e) => ShowFromTray();
    private void TrayToggle_Click(object sender, RoutedEventArgs e) => Toggle();

    private void TrayExit_Click(object sender, RoutedEventArgs e)
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && _appSettings.CloseToTray)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }
        base.OnClosing(e);
    }

    // ================= ДОПОМІЖНЕ =================
    private static ISampleProvider To48kStereo(ISampleProvider sp)
    {
        if (sp.WaveFormat.Channels == 1)
            sp = new MonoToStereoSampleProvider(sp);
        else if (sp.WaveFormat.Channels != 2)
            throw new InvalidOperationException(
                $"Непідтримувана кількість каналів: {sp.WaveFormat.Channels}.");

        if (sp.WaveFormat.SampleRate != Rate)
            sp = new WdlResamplingSampleProvider(sp, Rate);

        return sp;
    }

    // ================= СТАРТ =================
    private async Task AutoStartAsync()
    {
        // Після входу в Windows звукові пристрої можуть бути ще не готові, тому пробуємо кілька разів.
        for (int i = 0; i < 6 && !_running && !_exiting; i++)
        {
            await StartAsync();
            if (_running) return;
            await Task.Delay(5000);
        }
    }

    private async Task StartAsync()
    {
        if (_busy || _running) return;
        _busy = true;

        try
        {
            if (OutputCombo.SelectedItem is not MMDevice outDevice || MicCombo.SelectedItem is not MMDevice micDevice)
            {
                StatusText.Text = "Оберіть вихід і мікрофон.";
                return;
            }

            bool systemWide = SystemWideCheck.IsChecked == true;
            bool anySelected = _selectedNames.Any(n => !_blocked.Contains(n, StringComparer.OrdinalIgnoreCase));

            if (!systemWide && !anySelected && CurrentMode() != 0)
            {
                StatusText.Text = "Оберіть хоча б одну програму зі списку (або увімкніть весь системний звук, або режим «Лише мій голос»).";
                return;
            }

            var defaultRender = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (defaultRender.ID == outDevice.ID)
            {
                StatusText.Text = "Помилка: пристрій виводу Windows за замовчуванням збігається з обраним виходом " +
                                  "(кабелем). Поставте навушники пристроєм за замовчуванням.";
                return;
            }

            if (micDevice.FriendlyName.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
            {
                StatusText.Text = "Помилка: як мікрофон обрано віртуальний кабель (петля). Оберіть свій справжній мікрофон.";
                return;
            }

            _attachErrors.Clear();
            _retDropEv = _retDropMs = _retStarveEv = _retStarveMs = 0;
            _sessionStart = DateTime.Now;
            DiagText.Text = "";

            // --- Мікрофон (рушій Windows сам приводить до 48 кГц стерео float) ---
            var micFifo = new SampleFifo(Fmt, MicTargetMs, MicMaxMs);
            _micFifo = micFifo;
            _micRecorder = new WasapiRecorderBuilder()
                .WithDevice(micDevice)
                .WithFormat(Fmt)
                .WithBufferLength(CaptureBufferMs)
                .WithMmcssThreadPriority("Pro Audio")
                .Build();
            _micRecorder.DataAvailable += (buf, _, _, _) =>
                micFifo.Write(MemoryMarshal.Cast<byte, float>(buf));
            _micRecorder.RecordingStopped += (s, a) => OnFatalFailure(a.Exception);

            // --- Сума музичних джерел (програми додаються й прибираються на льоту) ---
            _musicSum = new SumProvider(Fmt);

            // --- Весь системний звук (за бажанням) ---
            if (systemWide)
            {
                var rec = new WasapiRecorderBuilder()
                    .WithLoopbackCapture()
                    .Build();

                var f = rec.WaveFormat;
                if (f.BitsPerSample != 32)
                {
                    rec.Dispose();
                    throw new InvalidOperationException(
                        $"Несподіваний формат системного звуку ({f.BitsPerSample} біт), очікувався float32.");
                }

                var fifo = new SampleFifo(f, MusicTargetMs, MusicMaxMs);
                _sysFifo = fifo;
                rec.DataAvailable += (buf, _, _, _) =>
                    fifo.Write(MemoryMarshal.Cast<byte, float>(buf));
                rec.RecordingStopped += (s, a) => OnFatalFailure(a.Exception);

                _systemRecorder = rec;
                _musicSum.Add(To48kStereo(fifo), "system");
            }

            // --- Мікшер і вивід у кабель ---
            _mixer = new DuckingMixer(_musicSum, micFifo, _settings);

            _player = new WasapiPlayerBuilder()
                .WithDevice(outDevice)
                .WithLatency(OutputLatencyMs)
                .WithMmcssThreadPriority("Pro Audio")
                .Build();
            _player.Init(_mixer.ToWaveProvider());

            _micRecorder.StartRecording();
            _systemRecorder?.StartRecording();
            _player.Play();

            _running = true;
            ToggleButton.Content = "Stop";
            SetControlsEnabled(false);
            UpdateTrayState();
            _watchTimer.Start();

            UpdateStatus();
            await SyncAppsAsync();
        }
        catch (Exception ex)
        {
            Cleanup();
            StatusText.Text = "Помилка: " + ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    // ================= АВТОПІДКЛЮЧЕННЯ ВИБРАНИХ ПРОГРАМ =================
    private async Task SyncAppsAsync()
    {
        if (!_running || _syncBusy) return;
        _syncBusy = true;

        try
        {
            var running = await Task.Run(GetRunningApps);
            if (!_running) return;

            // 1) відключити ті, що закрилися, перезапустилися або більше не вибрані
            foreach (var name in _attached.Keys.ToList())
            {
                var att = _attached[name];
                bool wanted = _selectedNames.Contains(name)
                              && !_blocked.Contains(name, StringComparer.OrdinalIgnoreCase);
                bool alive = running.TryGetValue(name, out var ra) && ra.Pid == att.Pid;
                if (!wanted || !alive) Detach(name);
            }

            // 2) підключити вибрані, що запущені
            foreach (var name in _selectedNames.ToList())
            {
                if (!_running) break;
                if (_blocked.Contains(name, StringComparer.OrdinalIgnoreCase) || _attached.ContainsKey(name)) continue;
                if (!running.TryGetValue(name, out var ra)) continue;
                await AttachAsync(name, ra.Pid);
            }

            // 3) оновити відображення
            foreach (var item in _apps)
            {
                item.Title = running.TryGetValue(item.ProcessName, out var r) ? r.Title : "(не запущено)";
                item.Attached = _attached.ContainsKey(item.ProcessName);
            }

            UpdateStatus();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Помилка оновлення програм: " + ex.Message;
        }
        finally
        {
            _syncBusy = false;
        }
    }

    private async Task AttachAsync(string name, uint pid)
    {
        var sum = _musicSum;
        if (sum == null) return;

        try
        {
            var fifo = new SampleFifo(Fmt, MusicTargetMs, MusicMaxMs);
            var rec = await new WasapiRecorderBuilder()
                .WithProcessLoopback(pid, ProcessLoopbackMode.IncludeTargetProcessTree)
                .WithFormat(Fmt)
                .BuildAsync();

            // за час очікування могли натиснути Stop
            if (!_running || !ReferenceEquals(sum, _musicSum))
            {
                rec.Dispose();
                return;
            }

            rec.DataAvailable += (buf, _, _, _) =>
                fifo.Write(MemoryMarshal.Cast<byte, float>(buf));
            rec.RecordingStopped += (s, a) => OnAppRecordingStopped(name);

            var channel = sum.Add(fifo, name);
            ApplyMix(channel, name);
            _attached[name] = new AttachedApp(pid, rec, fifo, channel);
            rec.StartRecording();
            _attachErrors.Remove(name);
        }
        catch (Exception ex)
        {
            _attachErrors[name] = ex.Message;
        }
    }

    private void OnAppRecordingStopped(string name)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_attached.ContainsKey(name))
            {
                Detach(name);
                UpdateStatus();
            }
        });
    }

    private void Detach(string name)
    {
        if (!_attached.Remove(name, out var att)) return;

        _retDropEv += att.Fifo.DropEvents;
        _retDropMs += att.Fifo.DroppedMs;
        _retStarveEv += att.Fifo.StarveEvents;
        _retStarveMs += att.Fifo.StarvedMs;

        _musicSum?.Remove(att.Channel);
        try { att.Recorder.StopRecording(); } catch { }
        try { att.Recorder.Dispose(); } catch { }

        foreach (var item in _apps)
            if (string.Equals(item.ProcessName, name, StringComparison.OrdinalIgnoreCase))
                item.Attached = false;
    }

    private void UpdateStatus()
    {
        if (!_running) return;

        var active = _attached.Keys.ToList();
        var waiting = _selectedNames
            .Where(n => !_blocked.Contains(n, StringComparer.OrdinalIgnoreCase) && !_attached.ContainsKey(n))
            .ToList();

        var parts = new List<string> { "Працює." };
        if (_systemRecorder != null) parts.Add("Передається ВЕСЬ системний звук.");
        parts.Add(active.Count > 0 ? "Передається: " + string.Join(", ", active) + "." : "Програм поки не підключено.");
        if (waiting.Count > 0) parts.Add("Очікую запуску: " + string.Join(", ", waiting) + ".");
        if (_settings.DenoiseMode != 0 && _mixer?.DenoiseError is { } dnErr)
            parts.Add("Шумозаглушення недоступне (" + dnErr + ").");
        if (_attachErrors.Count > 0)
            parts.Add("Помилки: " + string.Join("; ", _attachErrors.Select(kv => $"{kv.Key}: {kv.Value}")));

        StatusText.Text = string.Join(" ", parts);
    }

    private void SetControlsEnabled(bool enabled)
    {
        OutputCombo.IsEnabled = enabled;
        MicCombo.IsEnabled = enabled;
        SystemWideCheck.IsEnabled = enabled;

        BlockedList.IsEnabled = enabled;
        BlockedInput.IsEnabled = enabled;
        BlockAddButton.IsEnabled = enabled;
        BlockSelectedButton.IsEnabled = enabled;
        BlockRemoveButton.IsEnabled = enabled;
    }

    private void OnFatalFailure(Exception? ex)
    {
        if (ex == null) return;
        Dispatcher.BeginInvoke(() =>
        {
            Cleanup();
            StatusText.Text = "Зупинено через помилку пристрою: " + ex.Message;
        });
    }

    // ================= СТОП =================
    private void Stop()
    {
        Cleanup();
        StatusText.Text = "Зупинено";
    }

    private void Cleanup()
    {
        _running = false;
        _watchTimer.Stop();
        FinalizeDiagnostics();
        ToggleButton.Content = "Start";
        SetControlsEnabled(true);

        try { _player?.Stop(); } catch { }

        foreach (var name in _attached.Keys.ToList())
            Detach(name);

        try { _micRecorder?.StopRecording(); } catch { }
        try { _systemRecorder?.StopRecording(); } catch { }

        try { _player?.Dispose(); } catch { }
        try { _micRecorder?.Dispose(); } catch { }
        try { _systemRecorder?.Dispose(); } catch { }

        try { _mixer?.Dispose(); } catch { }

        _player = null;
        _micRecorder = null;
        _systemRecorder = null;
        _musicSum = null;
        _mixer = null;
        _micFifo = null;
        _sysFifo = null;

        foreach (var item in _apps) item.Attached = false;
        UpdateTrayState();
    }

    // ================= ДІАГНОСТИКА (Фаза 0) =================
    private (long dropEv, long dropMs, long starveEv, long starveMs) MusicTotals()
    {
        long de = _retDropEv, dm = _retDropMs, se = _retStarveEv, sm = _retStarveMs;

        void Add(SampleFifo f)
        {
            de += f.DropEvents; dm += f.DroppedMs;
            se += f.StarveEvents; sm += f.StarvedMs;
        }

        foreach (var a in _attached.Values) Add(a.Fifo);
        if (_sysFifo != null) Add(_sysFifo);
        return (de, dm, se, sm);
    }

    private string BuildDiagText()
    {
        var mic = _micFifo;
        if (mic == null) return "";
        var m = MusicTotals();
        var mx = _mixer;
        long rate = Fmt.SampleRate;
        long clipMs = mx == null ? 0 : mx.MicClipFrames * 1000 / rate;
        long limMs = mx == null ? 0 : mx.LimitedFrames * 1000 / rate;
        long overMs = mx == null ? 0 : mx.LimiterOverFrames * 1000 / rate;

        double musicPpm = 0;
        foreach (var a in _attached.Values)
            if (Math.Abs(a.Fifo.RatioPpm) > Math.Abs(musicPpm)) musicPpm = a.Fifo.RatioPpm;
        if (_sysFifo != null && Math.Abs(_sysFifo.RatioPpm) > Math.Abs(musicPpm)) musicPpm = _sysFifo.RatioPpm;

        return $"Діагностика від початку Start (ідеал: усюди 0):\n" +
               $"Підстройка годинників: мік {mic.RatioPpm:+0;-0;0} ppm (заповн. {mic.FillMs:0} мс), музика {musicPpm:+0;-0;0} ppm.\n" +
               $"Відкинуто: мік {mic.DropEvents} ({mic.DroppedMs} мс), музика {m.dropEv} ({m.dropMs} мс). " +
               $"Нестачі: мік {mic.StarveEvents} ({mic.StarvedMs} мс), музика {m.starveEv} ({m.starveMs} мс).\n" +
               $"Кліп мікрофона: {clipMs} мс. Лімітер працював: {limMs} мс, піки понад стелю: {overMs} мс.";
    }

    /// <summary>Фіксує підсумок сесії в UI і дописує рядок у diagnostics.log (для порівняння налаштувань).</summary>
    private void FinalizeDiagnostics()
    {
        if (_micFifo == null) return;
        string text = BuildDiagText();
        DiagText.Text = text;

        var dur = DateTime.Now - _sessionStart;
        if (dur.TotalSeconds < 5) return;

        try
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioBridge");
            System.IO.Directory.CreateDirectory(dir);
            string line = $"{_sessionStart:yyyy-MM-dd HH:mm:ss}\t{dur:hh\\:mm\\:ss}\t" +
                          text.Replace("\n", " | ").Replace("Діагностика від початку Start (ідеал: усюди 0): | ", "");
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "diagnostics.log"), line + Environment.NewLine);
        }
        catch { /* журнал не критичний */ }
    }

    // ================= ІНДИКАТОРИ =================
    private void OnMeterTick(object? sender, EventArgs e)
    {
        if (!_running || _mixer == null)
        {
            MicBar.Value = 0;
            OutBar.Value = 0;
            return;
        }

        // шкала мікрофона в дБ: 0..60 відповідає -60..0 дБ (збігається зі шкалою порога)
        MicBar.Value = Math.Clamp(LinearToDb(_mixer.MicPeak) + 60.0, 0.0, 60.0);
        MicBar.Foreground = _mixer.GateOpen ? Brushes.SeaGreen : Brushes.Gray;
        OutBar.Value = Math.Min(1.0, _mixer.OutPeak);
        if (++_diagTick % 10 == 0) DiagText.Text = BuildDiagText();
        _mixer.MicPeak = 0;
        _mixer.OutPeak = 0;
    }

    protected override void OnClosed(EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        UnregisterHotKey(handle, HkStart);
        UnregisterHotKey(handle, HkMode);
        UnregisterHotKey(handle, HkMute);
        _source?.RemoveHook(WndProc);

        SaveNow();
        Cleanup();
        Tray.Dispose();
        base.OnClosed(e);
    }
}
