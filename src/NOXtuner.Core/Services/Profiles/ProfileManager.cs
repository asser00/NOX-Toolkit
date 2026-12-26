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
        if (string.IsNullOrWhiteSpace(processName))
        {
            return null;
        }

        string normalized = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName[..^4]
            : processName;

        return Settings.Profiles.FirstOrDefault(p =>
        {
            if (string.IsNullOrWhiteSpace(p.AutoAttachProcessName)) return false;
            string target = p.AutoAttachProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? p.AutoAttachProcessName[..^4]
                : p.AutoAttachProcessName;
            return target.Equals(normalized, StringComparison.OrdinalIgnoreCase);
        });
    }

    public AppProfile CreateOrUpdate(AppProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        string name = string.IsNullOrWhiteSpace(profile.Name) ? "Profile" : profile.Name.Trim();
        profile.Name = name;

        int existingIndex = Settings.Profiles.FindIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (existingIndex >= 0)
        {
            Settings.Profiles[existingIndex] = profile.Clone();
        }
        else
        {
            Settings.Profiles.Add(profile.Clone());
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

        Settings.Profiles.RemoveAt(idx);
        if (Settings.ActiveProfileName.Equals(profileName, StringComparison.OrdinalIgnoreCase))
        {
            Settings.ActiveProfileName = Settings.Profiles[0].Name;
            ActiveProfileChanged?.Invoke(ActiveProfile);
        }

        Save();
        return true;
    }

    public void Save() => _store.Save(Settings);
}
