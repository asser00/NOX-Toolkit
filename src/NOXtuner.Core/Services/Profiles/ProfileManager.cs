using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.Profiles;

public sealed class ProfileManager
{
    private readonly ConfigStore _store;
    public NOXtunerSettings Settings { get; private set; }

    public event Action<AppProfile>? ActiveProfileChanged;

    public AppProfile ActiveProfile =>
        Settings.Profiles.FirstOrDefault(p => p.Name.Equals(Settings.ActiveProfileName, StringComparison.OrdinalIgnoreCase))
        ?? Settings.Profiles[0];

    public ProfileManager(ConfigStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        Settings = _store.Load();
        if (Settings.Profiles.Count == 0)
        {
            Settings.Profiles.Add(new AppProfile { Name = "Default" });
            Settings.ActiveProfileName = "Default";
        }
    }

    public AppProfile? MatchProcess(string processName)
    {
        string normalized = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        return Settings.Profiles.FirstOrDefault(p =>
        {
            string target = NormalizeProcessName(p.AutoAttachProcessName);
            return !string.IsNullOrEmpty(target) && target.Equals(normalized, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static string NormalizeProcessName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        string cleaned = value.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(cleaned)) return string.Empty;
        string trimmed = Path.GetFileName(cleaned);
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }

    public AppProfile CreateOrUpdate(AppProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string name = string.IsNullOrWhiteSpace(profile.Name) ? "Profile" : profile.Name.Trim();
        var cloned = profile.Clone();
        cloned.Name = name;

        int existingIndex = Settings.Profiles.FindIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
        {
            Settings.Profiles[existingIndex] = cloned;
        }
        else
        {
            Settings.Profiles.Add(cloned);
        }

        Settings.ActiveProfileName = name;
        Save();
        ActiveProfileChanged?.Invoke(ActiveProfile);
        return ActiveProfile;
    }

    public bool Activate(string profileName)
    {
        var profile = Settings.Profiles.FirstOrDefault(p => p.Name.Equals(profileName, StringComparison.OrdinalIgnoreCase));
        if (profile == null)
        {
            return false;
        }

        Settings.ActiveProfileName = profile.Name;
        Save();
        ActiveProfileChanged?.Invoke(profile);
        return true;
    }

    public bool Delete(string profileName)
    {
        if (Settings.Profiles.Count <= 1)
        {
            return false;
        }

        int idx = Settings.Profiles.FindIndex(p => p.Name.Equals(profileName, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            return false;
        }

        var target = Settings.Profiles[idx];
        bool activeDeleted = ReferenceEquals(target, ActiveProfile)
            || string.Equals(Settings.ActiveProfileName, target.Name, StringComparison.OrdinalIgnoreCase);
        Settings.Profiles.RemoveAt(idx);
        if (activeDeleted)
        {
            Settings.ActiveProfileName = Settings.Profiles[0].Name;
        }

        Save();
        if (activeDeleted)
        {
            ActiveProfileChanged?.Invoke(ActiveProfile);
        }
        return true;
    }

    public void ReplaceSettings(NOXtunerSettings newSettings)
    {
        ArgumentNullException.ThrowIfNull(newSettings);
        Settings = ConfigStore.Normalize(newSettings);
        Save();
        ActiveProfileChanged?.Invoke(ActiveProfile);
    }

    public void Save() => _store.Save(Settings);
}
