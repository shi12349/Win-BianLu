using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace BianLu;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AppSettings Load()
    {
        try
        {
            var file = AppPaths.SettingsFile;
            if (File.Exists(file))
            {
                var json = File.ReadAllText(file, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, Options);
                if (loaded != null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("读取设置失败，已使用默认设置", ex);
        }
        var defaults = new AppSettings();
        defaults.Normalize();
        return defaults;
    }

    public static bool Save(AppSettings settings)
    {
        try
        {
            settings.Normalize();
            Directory.CreateDirectory(AppPaths.DataDir);
            var json = JsonSerializer.Serialize(settings, Options);
            var file = AppPaths.SettingsFile;
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, file, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("保存设置失败", ex);
            return false;
        }
    }
}
