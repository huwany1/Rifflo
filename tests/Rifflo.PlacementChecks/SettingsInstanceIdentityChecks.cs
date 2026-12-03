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
            CheckFilesWithShortNames(temporary.FullName, ordinary);
            CheckInvalidSettingsDestinations(temporary.FullName);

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

    private static void CheckFilesWithShortNames(string directory, string defaultPath)
    {
        var path = Path.Join(directory, "Long Settings Profile.json");
        const string shortName = "RFLONG~1.JSO";
        var shortPath = Path.Join(directory, shortName);
        var extendedShortPath = @"\\?\" + shortPath;
        var store = new SettingsStore(path);
        var original = AppSettings.Defaults with { FontSize = 29 };
        Require(store.Save(original), "Could not prepare the long settings filename.");
        if (!RunFsUtil("file", "setshortname", path, shortName) || !File.Exists(extendedShortPath))
        {
            Console.WriteLine("SKIP  Settings short-name checks require Windows support for short filenames in this directory");
            return;
        }

        var name = SettingsInstanceIdentity.Get(path, defaultPath).Name;
        Require(SettingsStore.ResolveCurrentUserPath(extendedShortPath) == @"\\?\" + path &&
            SettingsInstanceIdentity.Get(extendedShortPath, defaultPath).Name == name &&
            SettingsInstanceIdentity.Get(shortPath, defaultPath).Name == name &&
            SettingsInstanceIdentity.Get(extendedShortPath, path).Name == SettingsInstanceIdentity.DefaultName,
            "The short filename and the long filename must use the same app instance.");

        var changed = original with { FontSize = 31 };
        var shortStore = new SettingsStore(extendedShortPath);
        Require(shortStore.Load() == original && shortStore.Save(changed) && store.Load() == changed,
            "Saving through an extended short filename must update the canonical file without removing its long name.");
        Require(new SettingsStore(extendedShortPath).Load() == changed &&
            SettingsInstanceIdentity.Get(extendedShortPath, defaultPath).Name == name,
            "Opening the short filename again must load the same app instance and saved settings.");

        Require(store.Save(original) && new SettingsStore(extendedShortPath).Load() == original,
            "Saving through the long filename must preserve access through the short filename.");
        Console.WriteLine("PASS  Settings short filenames share the original file and instance before and after atomic saves");
    }

    private static void CheckInvalidSettingsDestinations(string directory)
    {
        foreach (var path in new[] { Path.Join(directory, "NUL"), Path.Join(directory, "Profile.json:config") })
        {
            try
            {
                SettingsStore.ResolveCurrentUserPath(path);
                throw new InvalidOperationException($"A settings override that cannot be saved was accepted: {path}");
            }
            catch (ArgumentException) { }
        }

        var literalFile = @"\\?\" + Path.Join(directory, "NUL");
        var literalStore = new SettingsStore(SettingsStore.ResolveCurrentUserPath(literalFile));
        var expected = AppSettings.Defaults with { FontSize = 30 };
        Require(literalStore.Save(expected) && literalStore.Load() == expected,
            "An explicitly extended DOS name can still refer to an ordinary file.");
        File.Delete(literalFile);
        Console.WriteLine("PASS  Settings overrides reject a DOS device and a named stream while allowing literal extended names");
    }

    private static bool SetCaseSensitivity(string path, bool enabled)
        => RunFsUtil("file", "SetCaseSensitiveInfo", path, enabled ? "enable" : "disable");

    private static bool RunFsUtil(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(Path.Join(Environment.SystemDirectory, "fsutil.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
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
