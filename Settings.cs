using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AudioBridge;

/// <summary>Налаштування, що зберігаються між запусками (%AppData%\AudioBridge\settings.json).</summary>
public sealed class AppSettings
{
    public int Version { get; set; } = 0; // версія формату; див. SettingsStore.Migrate

    // Програми
    public List<string> BlockedProcesses { get; set; } = new();
    public List<string> SelectedProcesses { get; set; } = new(); // назви процесів, не PID
    public Dictionary<string, double> AppVolumes { get; set; } = new(); // гучність 0..1 на програму (за назвою процесу)
    public List<string> MutedProcesses { get; set; } = new();           // програми з вимкненим звуком (M)

    // Пристрої (за ID)
    public string? OutputDeviceId { get; set; }
    public string? MicDeviceId { get; set; }

    // Звук
    public double MusicGain { get; set; } = 1.0;       // 0..1 (вище 1 = ризик кліпінгу)
    public double MicGain { get; set; } = 1.0;         // 0..2
    public double DuckLevel { get; set; } = 0.3;
    public double ThresholdDb { get; set; } = -35;   // поріг гейта в дБ
    public int HoldMs { get; set; } = 300;           // утримання гейта після голосу, мс
    public int MinSoundMs { get; set; } = 25;        // мінімальна тривалість звуку для відкриття гейта, мс
    public int Mode { get; set; } = 1;               // 0: лише мікрофон, 1: мікрофон + музика, 2: лише музика
    public bool Denoise { get; set; } = false;       // ЗАСТАРІЛЕ (до версії 3), лишилось лише для міграції; див. DenoiseMode
    public int DenoiseMode { get; set; } = 0;        // 0: вимкнено, 1: RNNoise, 2: RNNoise лише як VAD
    public double DenoiseStrength { get; set; } = 1.0; // 0..1, сила шумозаглушення в режимі 1 (dry/wet)
    public double VadThreshold { get; set; } = 0.5;  // поріг ймовірності голосу для гейта (0 = вимкнено)
    public bool SystemWide { get; set; } = false;

    // Фільтр голосу (смуга пропускання), Гц
    public double VoiceHighPassHz { get; set; } = 80;     // зрізає гул і стукіт столу
    public bool VoiceFilterEnabled { get; set; } = true;   // фільтр голосу взагалі (HP); у режимі «лише музика» не діє
    public bool VoiceLowPassEnabled { get; set; } = false; // LP за замовчуванням вимкнено
    public double VoiceLowPassHz { get; set; } = 12000;   // 4500 було «глухо»; менше значення = жорсткіше проти клавіш

    // Поведінка програми
    public bool StartWithWindows { get; set; } = false;
    public bool StartMinimized { get; set; } = false;
    public bool AutoStartStreaming { get; set; } = false;
    public bool CloseToTray { get; set; } = false;
}

public static class SettingsStore
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AudioBridge", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return Migrate(JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings());
        }
        catch
        {
            // пошкоджений файл: починаємо з порожніх налаштувань
        }
        return Migrate(new AppSettings());
    }

    private const int CurrentVersion = 3;

    /// <summary>Приводить старий settings.json до нових безпечних значень (одноразово).</summary>
    private static AppSettings Migrate(AppSettings s)
    {
        if (s.Version < 2)
        {
            s.Denoise = false;                         // раніше було ввімкнено за замовчуванням
            if (s.MinSoundMs == 60) s.MinSoundMs = 25; // старе значення за замовчуванням
            s.MusicGain = Math.Min(s.MusicGain, 1.0);  // без підсилення музики вище 100%
            s.MicGain = Math.Min(s.MicGain, 2.0);
        }
        if (s.Version < 3)
        {
            s.DenoiseMode = s.Denoise ? 1 : 0;         // старий прапорець → новий режим
            s.DenoiseStrength = 1.0;
        }
        s.Version = CurrentVersion;
        return s;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // не вдалося зберегти: не критично для роботи
        }
    }
}
