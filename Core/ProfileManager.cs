using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dap500Bridge.Native;

namespace Dap500Bridge.Core;

public sealed class ProfileDefinition
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";

    [JsonPropertyName("extends")]
    public string? Extends { get; set; }

    [JsonPropertyName("priority")]
    public int Priority { get; set; } = 0;

    /// <summary>Case-insensitive regex or substring patterns matched against "TITLE | ATC MODEL".</summary>
    [JsonPropertyName("match")]
    public List<string> Match { get; set; } = new();

    /// <summary>Optional exclusions.</summary>
    [JsonPropertyName("exclude")]
    public List<string> Exclude { get; set; } = new();

    /// <summary>Control name (e.g. "HDG_INC", "AP", "NOSE_UP") -> action string.</summary>
    [JsonPropertyName("bindings")]
    public Dictionary<string, string> Bindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Optional long-press bindings (held >= 700ms) -> action string.</summary>
    [JsonPropertyName("longPress")]
    public Dictionary<string, string> LongPress { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ResolvedProfile
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public int Priority { get; init; }
    public List<string> Match { get; init; } = new();
    public List<string> Exclude { get; init; } = new();
    public Dictionary<string, string> Bindings { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> LongPress { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ProfileManager : IDisposable
{
    private readonly string _profilesDir;
    private readonly object _gate = new();
    private List<ResolvedProfile> _profiles = new();
    private ResolvedProfile _activeProfile = new() { Id = "universal", Name = "Universal Default" };
    private string? _manualProfileId;
    private string _lastAircraftKey = "";
    private FileSystemWatcher? _watcher;
    private DateTime _lastReload = DateTime.MinValue;

    public int AltStep { get; private set; } = 100; // 100 or 1000 ft
    public bool DebugLogging { get; set; }

    public string ProfilesDir => _profilesDir;
    public ResolvedProfile ActiveProfile { get { lock (_gate) return _activeProfile; } }
    public string? ManualProfileId { get { lock (_gate) return _manualProfileId; } }
    public IReadOnlyList<ResolvedProfile> Profiles { get { lock (_gate) return _profiles.ToList(); } }

    public event Action? StateChanged;
    public event Action<string, string>? StatusFlash;

    public ProfileManager(string profilesDir)
    {
        _profilesDir = profilesDir;
        Directory.CreateDirectory(_profilesDir);
        Reload();
        StartWatcher();
    }

    public void Dispose()
    {
        _watcher?.Dispose();
    }

    public void Reload()
    {
        lock (_gate)
        {
            var raw = new Dictionary<string, ProfileDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.GetFiles(_profilesDir, "*.json").OrderBy(f => f))
            {
                try
                {
                    var text = ReadAllTextWithRetry(file);
                    var def = JsonSerializer.Deserialize<ProfileDefinition>(text, new JsonSerializerOptions
                    {
                        ReadCommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    });
                    if (def != null && !string.IsNullOrWhiteSpace(def.Id))
                        raw[def.Id] = def;
                }
                catch (Exception ex)
                {
                    Log.Error($"Failed to parse profile {Path.GetFileName(file)}", ex);
                }
            }

            var resolved = new List<ResolvedProfile>();
            foreach (var def in raw.Values)
                resolved.Add(Resolve(def, raw, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));

            _profiles = resolved.OrderByDescending(p => p.Priority).ThenBy(p => p.Name).ToList();
            SelectActiveLocked();
            Log.Info($"Loaded {_profiles.Count} profiles; active=\"{_activeProfile.Name}\"");
        }

        StateChanged?.Invoke();
    }

    public void OnAircraftChanged(string title, string model)
    {
        lock (_gate)
        {
            _lastAircraftKey = $"{title} | {model}".Trim();
            SelectActiveLocked();
        }
        StateChanged?.Invoke();
    }

    public void SetManualProfile(string? profileId)
    {
        lock (_gate)
        {
            _manualProfileId = string.IsNullOrWhiteSpace(profileId) ? null : profileId;
            SelectActiveLocked();
        }
        StateChanged?.Invoke();
    }

    public void ToggleAltStep()
    {
        AltStep = AltStep == 100 ? 1000 : 100;
        Log.Info($"ALT knob step switched to {AltStep} ft");
        StatusFlash?.Invoke("ALT STEP", $"{AltStep} ft");
        StateChanged?.Invoke();
    }

    public bool HasLongPress(string controlName)
    {
        lock (_gate) return _activeProfile.LongPress.ContainsKey(controlName);
    }

    public void Execute(string controlName, bool isLongPress, SimConnectApi sim)
    {
        string? actionSpec;
        lock (_gate)
        {
            var dict = isLongPress ? _activeProfile.LongPress : _activeProfile.Bindings;
            if (!dict.TryGetValue(controlName, out actionSpec)) return;
        }

        if (string.IsNullOrWhiteSpace(actionSpec)) return;

        string expanded = actionSpec
            .Replace("{ALT_STEP}", AltStep.ToString(CultureInfo.InvariantCulture));

        if (DebugLogging)
            Log.Info($"BTN {(isLongPress ? controlName + " (LONG)" : controlName)} -> {expanded}");

        foreach (var step in expanded.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var alternatives = step.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var alt in alternatives)
            {
                if (TryDispatchSingle(alt, sim)) break;
            }
        }
    }

    private bool TryDispatchSingle(string action, SimConnectApi sim)
    {
        if (action.StartsWith("INTERNAL:", StringComparison.OrdinalIgnoreCase))
        {
            var cmd = action.Substring("INTERNAL:".Length).Trim().ToUpperInvariant();
            switch (cmd)
            {
                case "TOGGLE_ALT_STEP":
                    ToggleAltStep();
                    return true;

                case "SYNC_HDG":
                {
                    int deg = (int)Math.Round(sim.HeadingMagDeg) % 360;
                    if (deg <= 0) deg += 360;
                    bool ok = sim.SendKEvent("HEADING_BUG_SET", (uint)deg);
                    if (ok) StatusFlash?.Invoke("HDG SYNC", $"{deg:000}°");
                    return ok;
                }

                case "SYNC_ALT":
                {
                    int alt = (int)(Math.Round(sim.IndicatedAltFt / 100.0) * 100);
                    if (alt < 0) alt = 0;
                    bool ok = sim.SendKEvent("AP_ALT_VAR_SET_ENGLISH", (uint)alt);
                    if (ok) StatusFlash?.Invoke("ALT SYNC", $"{alt} ft");
                    return ok;
                }

                case "SMART_NOSE_UP":
                {
                    var ap = sim.AutopilotState;
                    if (ap.VerticalHold)
                        return sim.SendKEvent("AP_VS_VAR_INC", 0);
                    if (ap.FlcActive || ap.AirspeedHold)
                        return sim.SendKEvent("AP_SPD_VAR_DEC", 0); // Nose up slows target IAS to climb
                    return sim.SendKEvent("AP_PITCH_REF_INC_UP", 0);
                }

                case "SMART_NOSE_DOWN":
                {
                    var ap = sim.AutopilotState;
                    if (ap.VerticalHold)
                        return sim.SendKEvent("AP_VS_VAR_DEC", 0);
                    if (ap.FlcActive || ap.AirspeedHold)
                        return sim.SendKEvent("AP_SPD_VAR_INC", 0); // Nose down increases target IAS to descend
                    return sim.SendKEvent("AP_PITCH_REF_INC_DN", 0);
                }

                default:
                    return false;
            }
        }

        if (action.StartsWith("H:", StringComparison.OrdinalIgnoreCase))
        {
            var name = action.Substring(2).Trim();
            return sim.SendHEvent(name);
        }

        if (action.StartsWith("K:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = action.Substring(2).Trim();
            string name = rest;
            uint data = 0;
            int colon = rest.LastIndexOf(':');
            if (colon > 0 && uint.TryParse(rest.Substring(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                name = rest.Substring(0, colon);
                data = parsed;
            }

            return sim.SendKEvent(name, data);
        }

        return sim.SendKEvent(action, 0);
    }

    private void SelectActiveLocked()
    {
        if (_profiles.Count == 0) return;

        if (_manualProfileId != null)
        {
            var manual = _profiles.FirstOrDefault(p => p.Id.Equals(_manualProfileId, StringComparison.OrdinalIgnoreCase));
            if (manual != null)
            {
                _activeProfile = manual;
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(_lastAircraftKey))
        {
            foreach (var p in _profiles)
            {
                if (p.Match.Count == 0) continue;
                bool matched = p.Match.Any(pattern => IsMatch(_lastAircraftKey, pattern));
                if (!matched) continue;
                bool excluded = p.Exclude.Any(pattern => IsMatch(_lastAircraftKey, pattern));
                if (excluded) continue;

                _activeProfile = p;
                Log.Info($"Auto-selected profile \"{_activeProfile.Name}\" for \"{_lastAircraftKey}\"");
                return;
            }
        }

        _activeProfile = _profiles.FirstOrDefault(p => p.Id.Equals("universal", StringComparison.OrdinalIgnoreCase))
                         ?? _profiles.Last();
    }

    private static bool IsMatch(string input, string pattern)
    {
        try
        {
            return Regex.IsMatch(input, pattern, RegexOptions.IgnoreCase);
        }
        catch
        {
            return input.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static ResolvedProfile Resolve(
        ProfileDefinition def,
        Dictionary<string, ProfileDefinition> all,
        HashSet<string> visited)
    {
        var bindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var longPress = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(def.Extends) &&
            visited.Add(def.Id) &&
            all.TryGetValue(def.Extends!, out var parent))
        {
            var resolvedParent = Resolve(parent, all, visited);
            foreach (var kv in resolvedParent.Bindings) bindings[kv.Key] = kv.Value;
            foreach (var kv in resolvedParent.LongPress) longPress[kv.Key] = kv.Value;
        }

        foreach (var kv in def.Bindings)
        {
            if (string.IsNullOrWhiteSpace(kv.Value)) bindings.Remove(kv.Key);
            else bindings[kv.Key] = kv.Value;
        }

        foreach (var kv in def.LongPress)
        {
            if (string.IsNullOrWhiteSpace(kv.Value)) longPress.Remove(kv.Key);
            else longPress[kv.Key] = kv.Value;
        }

        return new ResolvedProfile
        {
            Id = def.Id,
            Name = string.IsNullOrWhiteSpace(def.Name) ? def.Id : def.Name,
            Priority = def.Priority,
            Match = def.Match,
            Exclude = def.Exclude,
            Bindings = bindings,
            LongPress = longPress,
        };
    }

    private static string ReadAllTextWithRetry(string path)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException) when (attempt < 2) { Thread.Sleep(60); }
        }
        return File.ReadAllText(path);
    }

    private void StartWatcher()
    {
        try
        {
            _watcher = new FileSystemWatcher(_profilesDir, "*.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };
            FileSystemEventHandler onChange = (_, _) =>
            {
                var now = DateTime.UtcNow;
                if ((now - _lastReload).TotalMilliseconds < 350) return;
                _lastReload = now;
                Task.Delay(150).ContinueWith(_ => Reload());
            };
            _watcher.Changed += onChange;
            _watcher.Created += onChange;
            _watcher.Deleted += onChange;
            _watcher.Renamed += (_, _) => onChange(this, null!);
        }
        catch (Exception ex)
        {
            Log.Warn($"Profile hot-reload watcher unavailable: {ex.Message}");
        }
    }
}
