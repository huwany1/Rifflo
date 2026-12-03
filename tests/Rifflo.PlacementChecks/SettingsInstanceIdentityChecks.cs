using System.Diagnostics;
using Rifflo.Settings;

internal static class SettingsInstanceIdentityChecks
{
    internal static void Run()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var temporary = Directory.CreateTempSubdirectory("RiffloSettingsIdentity-");
        try
        {
            var ordinary = Path.Join(temporary.FullName, "Default.json");
            File.WriteAllText(ordinary, "{}");
            var ordinaryAlias = Path.Join(temporary.FullName, "default.json");
            if (File.Exists(ordinaryAlias))
            {
                Require(SettingsInstanceIdentity.Get(ordinaryAlias, ordinary).Name == SettingsInstanceIdentity.DefaultName,
                    "An ordinary case-insensitive alias must activate the default profile.");
            }

            CheckOrdinaryCaseFolding(temporary.FullName, ordinary);
            CheckLiteralDirectorySuffixes(temporary.FullName);
            CheckDeviceNamedParentDirectory(temporary.FullName, ordinary);

            var sensitive = Directory.CreateDirectory(Path.Join(temporary.FullName, "Sensitive")).FullName;
            if (!SetCaseSensitivity(sensitive, enabled: true))
            {
                Console.WriteLine("SKIP  Case-sensitive settings profiles require a case-sensitive Windows directory");
                return;
            }

            var upper = Path.Join(sensitive, "Profile.json");
            var lower = Path.Join(sensitive, "profile.json");
            Require(SettingsInstanceIdentity.Get(lower, upper).Name != SettingsInstanceIdentity.DefaultName,
                "Different filenames in a case-sensitive directory must not activate the same profile.");
            Require(GetName(upper) != GetName(lower), "Case-sensitive alternate profiles need distinct instance names.");

            var beforeSave = GetName(upper);
            var upperStore = new SettingsStore(upper);
            var lowerStore = new SettingsStore(lower);
            Require(upperStore.Save(AppSettings.Defaults with { FontSize = 25 }) &&
                lowerStore.Save(AppSettings.Defaults with { FontSize = 31 }) && upperStore.Load().FontSize == 25 && lowerStore.Load().FontSize == 31,
                "Each case-sensitive profile must independently save and load its own settings.");
            Require(GetName(upper) == beforeSave && GetName(@"\\?\" + upper) == beforeSave,
                "Saving a profile or opening it through its extended path must preserve its instance name.");

            var inherited = Path.Join(sensitive, "NewParent", "Saved.json");
            var inheritedName = GetName(inherited);
            Require(new SettingsStore(inherited).Save(AppSettings.Defaults) && GetName(inherited) == inheritedName &&
                GetName(Path.Join(sensitive, "NewParent", "saved.json")) != inheritedName,
                "A newly created parent must retain the original case-sensitive instance name.");

            var mixedParent = Directory.CreateDirectory(Path.Join(sensitive, "UpperParent")).FullName;
            var distinctParent = Directory.CreateDirectory(Path.Join(sensitive, "upperparent")).FullName;
            Require(SetCaseSensitivity(mixedParent, enabled: false), "Could not prepare a case-insensitive child in the case-sensitive fixture.");
            var mixed = Path.Join(mixedParent, "Child", "Saved.json");
            var mixedName = GetName(mixed);
            Require(new SettingsStore(mixed).Save(AppSettings.Defaults) &&
                GetName(Path.Join(mixedParent, "child", "saved.json")) == mixedName &&
                GetName(Path.Join(distinctParent, "Child", "Saved.json")) != mixedName,
                "Case-insensitive descendants must share aliases while preserving the distinction in their case-sensitive ancestors.");
            Console.WriteLine("PASS  Settings instance names honor filesystem case sensitivity before and after saving");

            string GetName(string path) => SettingsInstanceIdentity.Get(path, ordinary).Name;
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static void CheckOrdinaryCaseFolding(string directory, string defaultPath)
    {
        var names = new (string First, string Second)[]
        {
            ("Profile.json", "profile.json"),
            ("Ω.json", "ω.json"),
            ("σ.json", "ς.json"),
            ("\U00010428.json", "\U00010400.json"),
            (@"Nested\Profile.json", @"nested\profile.json"),
            (@"σ\Profile.json", @"ς\profile.json")
        };
        foreach (var (first, second) in names)
        {
            var firstPath = Path.Join(directory, first);
            var secondPath = Path.Join(directory, second);
            var firstName = SettingsInstanceIdentity.Get(firstPath, defaultPath).Name;
            var secondName = SettingsInstanceIdentity.Get(secondPath, defaultPath).Name;
            var firstStore = new SettingsStore(firstPath);
            var secondStore = new SettingsStore(secondPath);
            var firstSettings = AppSettings.Defaults with { FontSize = 25 };
            var secondSettings = AppSettings.Defaults with { FontSize = 31 };

            Require(firstStore.Save(firstSettings), $"Could not create the settings profile {first}.");
            var aliases = File.Exists(secondPath);
            Require(secondStore.Save(secondSettings) && secondStore.Load() == secondSettings &&
                firstStore.Load() == (aliases ? secondSettings : firstSettings),
                $"Could not independently verify the on-disk relationship between {first} and {second}.");
            Require((firstName == secondName) == aliases &&
                SettingsInstanceIdentity.Get(firstPath, defaultPath).Name == firstName &&
                SettingsInstanceIdentity.Get(secondPath, defaultPath).Name == secondName,
                $"The instance names for {first} and {second} must match the filesystem before and after saving.");
        }

        Console.WriteLine("PASS  ASCII and Unicode settings instance names match filesystem aliases before and after saving");
    }

    private static void CheckLiteralDirectorySuffixes(string directory)
    {
        var originalDirectory = Directory.CreateDirectory(Path.Join(directory, "Settings")).FullName;
        var originalPath = Path.Join(originalDirectory, "Profile.json");
        var original = AppSettings.Defaults with { FontSize = 27 };
        var originalStore = new SettingsStore(originalPath);
        Require(originalStore.Save(original), "Could not prepare the ordinary settings profile.");

        foreach (var (suffix, saveThroughDevicePath) in new[] { (" ", false), (". ", true) })
        {
            var literalDirectory = originalDirectory + suffix;
            var profile = SettingsStore.ResolveCurrentUserPath(Path.Join(literalDirectory, "Profile.json"));
            var extendedProfile = @"\\?\" + profile;
            var deviceProfile = SettingsStore.ResolveCurrentUserPath(@"\\.\" + profile);
            var ntProfile = SettingsStore.ResolveCurrentUserPath(@"\??\" + profile);
            var expected = AppSettings.Defaults with { FontSize = 31 };
            var store = new SettingsStore(saveThroughDevicePath ? deviceProfile : profile);
            var name = SettingsInstanceIdentity.Get(profile, originalPath).Name;
            Require(store.Load() == AppSettings.Defaults && name != SettingsInstanceIdentity.DefaultName &&
                SettingsInstanceIdentity.Get(deviceProfile, originalPath).Name == name,
                "A different settings directory whose name ends in a space must start its own instance before saving.");

            try
            {
                Require(store.Save(expected) && new SettingsStore(profile).Load() == expected &&
                    new SettingsStore(deviceProfile).Load() == expected && new SettingsStore(extendedProfile).Load() == expected &&
                    originalStore.Load() == original,
                    "The device, ordinary and extended spellings must share the saved profile in the literal directory.");
                Require(SettingsInstanceIdentity.Get(profile, originalPath).Name == name &&
                    SettingsInstanceIdentity.Get(extendedProfile, originalPath).Name == name &&
                    SettingsInstanceIdentity.Get(deviceProfile, originalPath).Name == name,
                    "The literal directory's instance name must survive saving and match its extended alias.");
                var ntStore = new SettingsStore(ntProfile);
                var updated = expected with { FontSize = 33 };
                Require(ntStore.Load() == expected && ntStore.Save(updated) && store.Load() == updated &&
                    originalStore.Load() == original && SettingsInstanceIdentity.Get(ntProfile, originalPath).Name == name,
                    "The NT-style extended path must load and save the same profile in the literal directory.");
            }
            finally
            {
                var extendedDirectory = @"\\?\" + literalDirectory;
                if (Directory.Exists(extendedDirectory))
                    Directory.Delete(extendedDirectory, recursive: true);
            }
        }

        Console.WriteLine("PASS  Settings instance names preserve literal directory names ending in spaces");
    }

    private static void CheckDeviceNamedParentDirectory(string directory, string defaultPath)
    {
        var parent = Path.Join(directory, "NUL");
        var extendedParent = @"\\?\" + parent;
        var path = Path.Join(parent, "Profile.json");
        var extendedPath = Path.Join(extendedParent, "Profile.json");
        var ordinaryStore = new SettingsStore(path);
        var extendedStore = new SettingsStore(extendedPath);
        var name = SettingsInstanceIdentity.Get(path, defaultPath).Name;
        try
        {
            var expected = AppSettings.Defaults with { FontSize = 29 };
            Require(ordinaryStore.Save(expected) && extendedStore.Load() == expected,
                "A DOS device name inside the settings path must be created and used as a directory.");
            var updated = expected with { FontSize = 30 };
            Require(extendedStore.Save(updated) && ordinaryStore.Load() == updated &&
                SettingsInstanceIdentity.Get(path, defaultPath).Name == name &&
                SettingsInstanceIdentity.Get(extendedPath, defaultPath).Name == name,
                "Ordinary and extended paths must keep the same profile after saving through either spelling.");
        }
        finally
        {
            if (Directory.Exists(extendedParent))
                Directory.Delete(extendedParent, recursive: true);
        }

        Console.WriteLine("PASS  Settings paths can save through a directory with a DOS device name");
    }

    private static bool SetCaseSensitivity(string path, bool enabled)
    {
        var startInfo = new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "fsutil.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "file", "SetCaseSensitiveInfo", path, enabled ? "enable" : "disable" })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
