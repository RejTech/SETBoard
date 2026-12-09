using Avalonia.Media;
using Avalonia.Media.Imaging;
using System.Text.Json;

namespace SETBoard.Visualizer;

/// <summary>
/// 相册服务：管理照片存储、设置持久化。
/// </summary>
internal sealed class AlbumService
{
    private static readonly string DataDir = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SETBoard", "Visualizer");

    private static readonly string PhotosDir = Path.Combine(DataDir, "Photos");
    private static readonly string SettingsFile = Path.Combine(DataDir, "settings.json");

    private readonly List<PhotoInfo> _photos = new();

    public string? LastDeviceId { get; set; }
    public int LastRotation { get; set; }
    public int Count => _photos.Count;

    public IReadOnlyList<PhotoInfo> Photos => _photos.OrderByDescending(p => p.Index).ToList().AsReadOnly();

    public PhotoInfo? this[int index] => _photos.FirstOrDefault(p => p.Index == index);

    public void Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                var json = File.ReadAllText(SettingsFile);
                var settings = JsonSerializer.Deserialize<SettingsData>(json);
                if (settings is not null)
                {
                    LastDeviceId = settings.DeviceId;
                    LastRotation = settings.Rotation;
                }
            }

            if (Directory.Exists(PhotosDir))
            {
                var files = Directory.GetFiles(PhotosDir, "*.png")
                    .OrderByDescending(f => new FileInfo(f).LastWriteTime)
                    .ToList();

                foreach (var file in files)
                {
                    var idx = GetPhotoIndex(file);
                    if (idx >= 0)
                    {
                        _photos.Add(new PhotoInfo
                        {
                            Index = idx,
                            FilePath = file,
                            Timestamp = new FileInfo(file).LastWriteTime,
                        });
                    }
                }
            }
        }
        catch { }
    }

    public void AddPhoto(Bitmap? withAnnotation, Bitmap? rawFrame)
    {
        Directory.CreateDirectory(PhotosDir);

        int idx = _photos.Count > 0 ? _photos.Max(p => p.Index) + 1 : 1;

        string? pathWithAnnotation = null;
        if (withAnnotation is not null)
        {
            var file = Path.Combine(PhotosDir, $"photo_{idx:D4}.png");
            SavePng(withAnnotation, file);
            pathWithAnnotation = file;
        }

        if (rawFrame is not null && pathWithAnnotation is not null)
        {
            var rawFile = Path.Combine(PhotosDir, $"photo_{idx:D4}_raw.png");
            SavePng(rawFrame, rawFile);
        }

        _photos.Add(new PhotoInfo
        {
            Index = idx,
            FilePath = pathWithAnnotation ?? throw new InvalidOperationException("No photo data"),
            Timestamp = DateTime.Now,
        });

        while (_photos.Count > 100)
        {
            var oldest = _photos.OrderBy(p => p.Index).First();
            try { File.Delete(oldest.FilePath); } catch { }
            try
            {
                var rawFile = Path.Combine(PhotosDir, $"photo_{oldest.Index:D4}_raw.png");
                if (File.Exists(rawFile)) File.Delete(rawFile);
            }
            catch { }
            _photos.Remove(oldest);
        }

        SaveSettings();
    }

    public bool ExportPhoto(int index, string filePath)
    {
        var photo = _photos.FirstOrDefault(p => p.Index == index);
        if (photo is null || !File.Exists(photo.FilePath)) return false;
        try { File.Copy(photo.FilePath, filePath, true); return true; }
        catch { return false; }
    }

    public bool ExportRawPhoto(int index, string filePath)
    {
        var photo = _photos.FirstOrDefault(p => p.Index == index);
        if (photo is null) return false;
        var rawPath = Path.Combine(PhotosDir, $"photo_{index:D4}_raw.png");
        if (!File.Exists(rawPath)) return false;
        try { File.Copy(rawPath, filePath, true); return true; }
        catch { return false; }
    }

    public void DeletePhoto(int index)
    {
        var photo = _photos.FirstOrDefault(p => p.Index == index);
        if (photo is null) return;
        try { File.Delete(photo.FilePath); } catch { }
        try
        {
            var rawFile = Path.Combine(PhotosDir, $"photo_{index:D4}_raw.png");
            if (File.Exists(rawFile)) File.Delete(rawFile);
        }
        catch { }
        _photos.Remove(photo);
        SaveSettings();
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var settings = new SettingsData { DeviceId = LastDeviceId, Rotation = LastRotation };
            var json = JsonSerializer.Serialize(settings);
            File.WriteAllText(SettingsFile, json);
        }
        catch { }
    }

    private static void SavePng(Bitmap bitmap, string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
            bitmap.Save(fs);
        }
        catch { }
    }

    private static int GetPhotoIndex(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        if (name.StartsWith("photo_", StringComparison.Ordinal))
        {
            var numStr = name.Substring(6);
            if (int.TryParse(numStr, out var idx)) return idx;
        }
        return -1;
    }

    public class PhotoInfo
    {
        public int Index { get; set; }
        public string FilePath { get; set; } = "";
        public DateTime Timestamp { get; set; }
    }

    private class SettingsData
    {
        public string? DeviceId { get; set; }
        public int Rotation { get; set; }
    }
}
