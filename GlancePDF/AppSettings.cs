using System;
using System.IO;
using System.Text.Json;

namespace GlancePDF
{
    public class AppSettings
    {
        public double WindowWidth { get; set; } = 1000;
        public double WindowHeight { get; set; } = 700;
        public double WindowTop { get; set; } = -1;
        public double WindowLeft { get; set; } = -1;
        public int ThumbnailSize { get; set; } = 160;
        public bool IsZoomEnabled { get; set; } = false;
        public double ZoomX { get; set; } = 0.5; // 0.0 to 1.0 (Center default)
        public double ZoomY { get; set; } = 0.0; // 0.0 to 1.0 (Top default)
        public int MaxSearchDepth { get; set; } = 0; // 0: current folder, 1+: subfolders depth

        private static readonly string SettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GlancePDF",
            "settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    string json = File.ReadAllText(SettingsPath);
                    return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                }
            }
            catch { /* Ignore errors */ }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                string? dir = Path.GetDirectoryName(SettingsPath);
                if (dir != null && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SettingsPath, json);
            }
            catch { /* Ignore errors */ }
        }
    }
}
