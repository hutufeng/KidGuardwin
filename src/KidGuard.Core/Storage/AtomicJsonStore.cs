using System.Text.Json;
using KidGuard.Core.Config;

namespace KidGuard.Core.Storage;

public static class AtomicJsonStore
{
    public static T LoadOrCreate<T>(string path, Func<T> factory)
    {
        try
        {
            if (File.Exists(path))
            {
                var json = File.ReadAllText(path);
                var data = JsonSerializer.Deserialize<T>(json, AppConfig.JsonOptions);
                if (data is not null)
                    return data;
            }
        }
        catch
        {
            // 文件损坏时重建默认值，保证主流程可用
        }

        return factory();
    }

    public static void Save<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        var json = JsonSerializer.Serialize(value, AppConfig.JsonOptions);
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 忽略删除瞬时占用，下次清理会重试
        }
    }
}
