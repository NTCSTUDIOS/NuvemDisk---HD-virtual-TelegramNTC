using System.Text.Json;
using NuvemDisk.Core.Interfaces;
using NuvemDisk.Core.Models;

namespace NuvemDisk.Core.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;
    private readonly object _lock = new();
    private AppSettings _current;

    public event EventHandler<AppSettings>? SettingsChanged;

    public SettingsService(string? appDataRoot = null)
    {
        var root = appDataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NuvemDisk");
        Directory.CreateDirectory(root);
        _settingsPath = Path.Combine(root, "settings.json");
        _current = LoadInternal();
    }

    public AppSettings Current
    {
        get
        {
            lock (_lock)
            {
                return Clone(_current);
            }
        }
    }

    public void Save(AppSettings updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        updated.DriveLetter = char.ToUpperInvariant(updated.DriveLetter);
        if (updated.DriveLetter is < 'A' or > 'Z')
            updated.DriveLetter = 'T';

        updated.MaxConcurrentTransfers = Math.Clamp(updated.MaxConcurrentTransfers, 1, 8);
        updated.VirtualCapacityBytes = Math.Clamp(
            updated.VirtualCapacityBytes,
            1024L * 1024 * 1024 * 1024, // min 1 TB
            AppSettings.OnePetabyteBytes); // max 1 PB
        updated.MaxCacheBytes = Math.Max(256L * 1024 * 1024, updated.MaxCacheBytes); // min 256 MB
        updated.ChunkSizeBytes = Math.Clamp(
            updated.ChunkSizeBytes,
            1024L * 1024, // min 1 MB
            AppSettings.MaxSingleTelegramPartBytes);

        if (string.IsNullOrWhiteSpace(updated.VolumeLabel))
            updated.VolumeLabel = "NuvemDisk";

        lock (_lock)
        {
            _current = Clone(updated);
            var json = JsonSerializer.Serialize(_current, JsonOpts);
            File.WriteAllText(_settingsPath, json);
        }

        SettingsChanged?.Invoke(this, Clone(updated));
    }

    private AppSettings LoadInternal()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath);
                var parsed = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (parsed != null)
                    return parsed;
            }
        }
        catch
        {
            // Fall back to defaults if settings file is corrupt
        }

        return new AppSettings();
    }

    private static AppSettings Clone(AppSettings s) => new()
    {
        DriveLetter = s.DriveLetter,
        VolumeLabel = s.VolumeLabel,
        VirtualCapacityBytes = s.VirtualCapacityBytes,
        ChunkSizeBytes = s.ChunkSizeBytes,
        CacheDirectory = s.CacheDirectory,
        MaxCacheBytes = s.MaxCacheBytes,
        MaxConcurrentTransfers = s.MaxConcurrentTransfers,
        StartWithWindows = s.StartWithWindows,
        AutoMountOnConnect = s.AutoMountOnConnect,
        AutoReconnect = s.AutoReconnect,
        EnableNotifications = s.EnableNotifications,
        Theme = s.Theme,
        StorageChannelId = s.StorageChannelId,
        StorageChannelTitle = s.StorageChannelTitle
    };
}
