using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SE2Core;

namespace SE2WheelControls;

/// <summary>
/// Serialized per-wheel settings saved per world and per grid.
/// Pure data (no game types).
/// </summary>
internal sealed class SavedWheelSettings
{
    public bool SteeringEnabled { get; set; }
    public bool InvertSteering { get; set; }
    public float PowerPercent { get; set; } = 100f;
    public float HeightOffsetMeters { get; set; }
    public float StrengthPercent { get; set; } = 50f;
    public float MaxSteerAngleDeg { get; set; } = 20f;
    public float PropulsionOverridePercent { get; set; }

    public static SavedWheelSettings FromConfig(WheelConfig cfg) => new()
    {
        SteeringEnabled = cfg.SteeringEnabled,
        InvertSteering = cfg.InvertSteering,
        PowerPercent = MathF.Round(cfg.PowerPercent, 2),
        HeightOffsetMeters = MathF.Round(cfg.HeightOffsetMeters, 4),
        StrengthPercent = MathF.Round(cfg.StrengthPercent, 2),
        MaxSteerAngleDeg = MathF.Round(cfg.MaxSteerAngleDeg, 2),
        PropulsionOverridePercent = MathF.Round(cfg.PropulsionOverridePercent, 2)
    };
}

internal sealed class SavedGridWheels
{
    public string GridName { get; set; } = string.Empty;
    public Dictionary<string, SavedWheelSettings> Wheels { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class SavedWorldWheels
{
    public int SchemaVersion { get; set; } = 1;
    public string WorldId { get; set; } = string.Empty;
    public string SaveName { get; set; } = string.Empty;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public Dictionary<string, SavedGridWheels> Grids { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Automatically persists wheel settings per world and per grid to:
///   %APPDATA%\SpaceEngineers2\WheelControls\Worlds\&lt;worldId&gt;.json
/// (or ~/.config/SpaceEngineers2/WheelControls/Worlds/&lt;worldId&gt;.json on native Linux).
///
/// Writes are debounced and atomic (write to .tmp then move) so rapid slider drags
/// never stall the server physics tick or leave half-written JSON files behind.
/// </summary>
internal sealed class WheelPersistenceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(500);

    private readonly object _lock = new();
    private readonly string _worldsDir;

    private string? _activeWorldKey;
    private SavedWorldWheels? _activeWorld;
    private bool _dirty;
    private DateTime _lastChangeUtc;

    public WheelPersistenceStore()
    {
        _worldsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SpaceEngineers2",
            "WheelControls",
            "Worlds");
    }

    public bool HasActiveWorld
    {
        get
        {
            lock (_lock)
                return _activeWorld != null && !string.IsNullOrEmpty(_activeWorldKey);
        }
    }

    public string? ActiveWorldKey
    {
        get
        {
            lock (_lock)
                return _activeWorldKey;
        }
    }

    public static string MakeBlockKey(int x, int y, int z) =>
        string.Create(CultureInfo.InvariantCulture, $"{x},{y},{z}");

    public static string MakeGridKey(int gridId) =>
        gridId.ToString(CultureInfo.InvariantCulture);

    public static string? BuildWorldKey(Guid persistentId, string? saveName)
    {
        if (persistentId != Guid.Empty)
            return persistentId.ToString("N", CultureInfo.InvariantCulture);

        if (string.IsNullOrWhiteSpace(saveName))
            return null;

        Span<char> buf = stackalloc char[Math.Min(saveName.Length, 64)];
        int len = 0;
        foreach (char c in saveName.Trim())
        {
            if (len >= buf.Length)
                break;
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
                buf[len++] = char.ToLowerInvariant(c);
            else if (char.IsWhiteSpace(c))
                buf[len++] = '_';
        }
        return len > 0 ? "name_" + new string(buf[..len]) : null;
    }

    /// <summary>
    /// Switches to a newly loaded world session: flushes any pending save for the previous world,
    /// then loads the JSON file for <paramref name="worldKey"/> if it exists.
    /// </summary>
    public int LoadWorld(string worldKey, string? saveName)
    {
        FlushNow();

        string filePath = GetWorldFilePath(worldKey);
        SavedWorldWheels loaded;
        int wheelCount = 0;

        try
        {
            if (File.Exists(filePath))
            {
                string json = File.ReadAllText(filePath);
                SavedWorldWheels? parsed = JsonSerializer.Deserialize<SavedWorldWheels>(json, JsonOptions);
                if (parsed != null)
                {
                    parsed.Grids ??= new Dictionary<string, SavedGridWheels>(StringComparer.Ordinal);
                    foreach (var g in parsed.Grids.Values)
                    {
                        g.Wheels ??= new Dictionary<string, SavedWheelSettings>(StringComparer.Ordinal);
                        wheelCount += g.Wheels.Count;
                    }
                    loaded = parsed;
                }
                else
                {
                    loaded = CreateEmptyWorld(worldKey, saveName);
                }
            }
            else
            {
                loaded = CreateEmptyWorld(worldKey, saveName);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Failed to load saved wheel settings from '{filePath}': {ex.Message}");
            loaded = CreateEmptyWorld(worldKey, saveName);
            wheelCount = 0;
        }

        loaded.WorldId = worldKey;
        if (!string.IsNullOrWhiteSpace(saveName))
            loaded.SaveName = saveName;

        lock (_lock)
        {
            _activeWorldKey = worldKey;
            _activeWorld = loaded;
            _dirty = false;
        }

        Log.Write($"Persistence attached to world '{loaded.SaveName}' ({worldKey}): {wheelCount} saved wheel(s) across {loaded.Grids.Count} grid(s).");
        return wheelCount;
    }

    /// <summary>
    /// Handles Save-As / first save when the active world's PersistentID changes mid-session:
    /// keeps all current in-memory grid/wheel settings and writes them under the new world key.
    /// </summary>
    public void MigrateActiveWorld(string newWorldKey, string? saveName)
    {
        bool shouldWrite = false;
        lock (_lock)
        {
            if (string.Equals(_activeWorldKey, newWorldKey, StringComparison.Ordinal))
            {
                if (_activeWorld != null && !string.IsNullOrWhiteSpace(saveName))
                    _activeWorld.SaveName = saveName;
                return;
            }

            if (_activeWorld == null)
            {
                _activeWorld = CreateEmptyWorld(newWorldKey, saveName);
            }
            else
            {
                _activeWorld.WorldId = newWorldKey;
                if (!string.IsNullOrWhiteSpace(saveName))
                    _activeWorld.SaveName = saveName;
                if (CountWheelsLocked(_activeWorld) > 0)
                {
                    _dirty = true;
                    _lastChangeUtc = DateTime.UtcNow;
                    shouldWrite = true;
                }
            }

            _activeWorldKey = newWorldKey;
        }

        Log.Write($"Persistence migrated active world to '{saveName}' ({newWorldKey}).");
        if (shouldWrite)
            FlushNow();
    }

    public void UnloadWorld()
    {
        FlushNow();
        lock (_lock)
        {
            _activeWorldKey = null;
            _activeWorld = null;
            _dirty = false;
        }
    }

    public bool TryGet(int gridId, string blockKey, out SavedWheelSettings? settings)
    {
        settings = null;
        if (gridId < 0)
            return false;

        lock (_lock)
        {
            if (_activeWorld == null)
                return false;

            string gridKey = MakeGridKey(gridId);
            if (!_activeWorld.Grids.TryGetValue(gridKey, out SavedGridWheels? grid))
                return false;

            return grid.Wheels.TryGetValue(blockKey, out settings);
        }
    }

    public void Set(int gridId, string? gridName, string blockKey, SavedWheelSettings settings)
    {
        if (gridId < 0)
            return;

        lock (_lock)
        {
            if (_activeWorld == null || string.IsNullOrEmpty(_activeWorldKey))
                return;

            string gridKey = MakeGridKey(gridId);
            if (!_activeWorld.Grids.TryGetValue(gridKey, out SavedGridWheels? grid))
            {
                grid = new SavedGridWheels();
                _activeWorld.Grids[gridKey] = grid;
            }

            if (!string.IsNullOrWhiteSpace(gridName))
                grid.GridName = gridName;

            grid.Wheels[blockKey] = settings;
            _dirty = true;
            _lastChangeUtc = DateTime.UtcNow;
        }
    }

    public void Remove(int gridId, string blockKey)
    {
        if (gridId < 0)
            return;

        lock (_lock)
        {
            if (_activeWorld == null || string.IsNullOrEmpty(_activeWorldKey))
                return;

            string gridKey = MakeGridKey(gridId);
            if (!_activeWorld.Grids.TryGetValue(gridKey, out SavedGridWheels? grid))
                return;

            if (!grid.Wheels.Remove(blockKey))
                return;

            if (grid.Wheels.Count == 0)
                _activeWorld.Grids.Remove(gridKey);

            _dirty = true;
            _lastChangeUtc = DateTime.UtcNow;
        }
    }

    public void FlushIfDue()
    {
        string? worldKey;
        string? json;
        bool deleteFile;

        lock (_lock)
        {
            if (!_dirty || _activeWorld == null || string.IsNullOrEmpty(_activeWorldKey))
                return;

            if (DateTime.UtcNow - _lastChangeUtc < DebounceDelay)
                return;

            (worldKey, json, deleteFile) = PrepareWriteLocked();
        }

        WritePrepared(worldKey, json, deleteFile);
    }

    public void FlushNow()
    {
        string? worldKey;
        string? json;
        bool deleteFile;

        lock (_lock)
        {
            if (!_dirty || _activeWorld == null || string.IsNullOrEmpty(_activeWorldKey))
                return;

            (worldKey, json, deleteFile) = PrepareWriteLocked();
        }

        WritePrepared(worldKey, json, deleteFile);
    }

    private (string worldKey, string? json, bool deleteFile) PrepareWriteLocked()
    {
        _dirty = false;
        string worldKey = _activeWorldKey!;
        SavedWorldWheels world = _activeWorld!;
        world.UpdatedUtc = DateTime.UtcNow;

        if (CountWheelsLocked(world) == 0)
            return (worldKey, null, true);

        string json = JsonSerializer.Serialize(world, JsonOptions);
        return (worldKey, json, false);
    }

    private void WritePrepared(string? worldKey, string? json, bool deleteFile)
    {
        if (string.IsNullOrEmpty(worldKey))
            return;

        string filePath = GetWorldFilePath(worldKey);
        try
        {
            if (deleteFile)
            {
                if (File.Exists(filePath))
                    File.Delete(filePath);
                return;
            }

            if (json == null)
                return;

            Directory.CreateDirectory(_worldsDir);
            string tmpPath = filePath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Write($"Failed to save wheel settings to '{filePath}': {ex.Message}");
        }
    }

    private string GetWorldFilePath(string worldKey) =>
        Path.Combine(_worldsDir, worldKey + ".json");

    private static SavedWorldWheels CreateEmptyWorld(string worldKey, string? saveName) => new()
    {
        SchemaVersion = 1,
        WorldId = worldKey,
        SaveName = saveName ?? string.Empty,
        UpdatedUtc = DateTime.UtcNow
    };

    private static int CountWheelsLocked(SavedWorldWheels world)
    {
        int total = 0;
        foreach (var g in world.Grids.Values)
            total += g.Wheels.Count;
        return total;
    }
}
