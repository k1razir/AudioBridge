using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AudioBridge;

/// <summary>Налаштування, що зберігаються між запусками (%AppData%\AudioBridge\settings.json).</summary>
public sealed class AppSettings
{
    // Програми
    public List<string> BlockedProcesses { get; set; } = new();
    public List<string> SelectedProcesses { get; set; } = new(); // назви процесів, не PID

    // Пристрої (за ID)
    public string? OutputDeviceId { get; set; }
    public string? MicDeviceId { get; set; }

    // Звук
    public double MusicGain { get; set; } = 1.0;
    public double MicGain { get; set; } = 1.0;
    public double DuckLevel { get; set; } = 0.3;
    public double ThresholdDb { get; set; } = -35;   // поріг гейта в дБ
    public int HoldMs { get; set; } = 300;           // утримання гейта після голосу, мс
    public int MinSoundMs { get; set; } = 60;        // мінімальна тривалість звуку для відкриття гейта, мс
    public int Mode { get; set; } = 1;               // 0: лише мікрофон, 1: мікрофон + музика, 2: лише музика
    public bool Denoise { get; set; } = true;        // шумозаглушення голосу (RNNoise)
    public double VadThreshold { get; set; } = 0.5;  // поріг ймовірності голосу для гейта (0 = вимкнено)
    public bool SystemWide { get; set; } = false;

    // Фільтр голосу (смуга пропускання), Гц
    public double VoiceHighPassHz { get; set; } = 80;     // зрізає гул і стукіт столу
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
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // пошкоджений файл: починаємо з порожніх налаштувань
        }
        return new AppSettings();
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
