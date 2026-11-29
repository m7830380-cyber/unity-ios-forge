using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Callbacks;
using UnityEditor.iOS.Xcode;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// Builds the IL2CPP iOS player "shell" for any Mono game: it contains the game's patched assemblies plus the
// forge touch layer (Assets/Plugins/Game, filled by CI, never committed). The game's converted data files
// replace the shell's own in the .app afterwards (tools/package_ipa.py).
// Compiles on Unity 2019.4 through 6000.x. Per-game settings come from the environment (set by the workflow):
//   FORGE_PRODUCT, FORGE_BUNDLE_ID, FORGE_VERSION, FORGE_COLOR_SPACE (linear|gamma), FORGE_INPUT (0|1|2),
//   FORGE_ORIENTATION (landscape|portrait|auto), SHELL_OUT, SHELL_DEBUG_OUT.
// Generalised from the PEAK / R.E.P.O. / People Playground shells.
public static class ForgeShellBuild
{
    const string ScenePath = "Assets/Scenes/Boot.unity";
    const string PluginDir = "Assets/Plugins/Game";

    static string Env(string k, string d) { var v = Environment.GetEnvironmentVariable(k); return string.IsNullOrEmpty(v) ? d : v; }

    public static void Build()
    {
        string outDir = Env("SHELL_OUT", "Build/iOS");
        string product = Env("FORGE_PRODUCT", "Game");
        string bundleId = Env("FORGE_BUNDLE_ID", "com.forge.game");
        string version = Env("FORGE_VERSION", "1.0");
        string orientation = Env("FORGE_ORIENTATION", "landscape");

        if (!File.Exists(ScenePath))
        {
            Directory.CreateDirectory("Assets/Scenes");
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            EditorSceneManager.SaveScene(scene, ScenePath);
        }
        WriteLinkXml();

        EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.iOS, BuildTarget.iOS);

        PlayerSettings.companyName = "Forge";
        PlayerSettings.productName = product;
        PlayerSettings.bundleVersion = NumericVersion(version);
        PlayerSettings.iOS.buildNumber = Env("GITHUB_RUN_NUMBER", "1");
#if UNITY_2021_2_OR_NEWER
        var t = NamedBuildTarget.iOS;
        PlayerSettings.SetApplicationIdentifier(t, bundleId);
        PlayerSettings.SetScriptingBackend(t, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetIl2CppCompilerConfiguration(t, Il2CppCompilerConfiguration.Release);
        PlayerSettings.SetApiCompatibilityLevel(t, ApiCompatibilityLevel.NET_Unity_4_8);
#if UNITY_2022_1_OR_NEWER
        PlayerSettings.SetManagedStrippingLevel(t, ManagedStrippingLevel.Minimal);
#else
        PlayerSettings.SetManagedStrippingLevel(t, ManagedStrippingLevel.Low);
#endif
#else
        var g = BuildTargetGroup.iOS;
        PlayerSettings.SetApplicationIdentifier(g, bundleId);
        PlayerSettings.SetScriptingBackend(g, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetIl2CppCompilerConfiguration(g, Il2CppCompilerConfiguration.Release);
        PlayerSettings.SetApiCompatibilityLevel(g, ApiCompatibilityLevel.NET_4_6);
        PlayerSettings.SetManagedStrippingLevel(g, ManagedStrippingLevel.Low);
#endif
        PlayerSettings.stripEngineCode = false;
        PlayerSettings.allowUnsafeCode = true;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.iOS, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.iOS, new[] { GraphicsDeviceType.Metal });
        PlayerSettings.colorSpace = Env("FORGE_COLOR_SPACE", "linear") == "gamma" ? ColorSpace.Gamma : ColorSpace.Linear;
        PlayerSettings.MTRendering = true;
        PlayerSettings.iOS.targetOSVersionString = "15.0";
        PlayerSettings.iOS.sdkVersion = iOSSdkVersion.DeviceSDK;
        PlayerSettings.iOS.targetDevice = iOSTargetDevice.iPhoneAndiPad;
        PlayerSettings.iOS.requiresFullScreen = true;
        PlayerSettings.iOS.hideHomeButton = true;
        PlayerSettings.iOS.deferSystemGesturesMode = UnityEngine.iOS.SystemGestureDeferMode.All;
        PlayerSettings.iOS.appInBackgroundBehavior = iOSAppInBackgroundBehavior.Suspend;
        PlayerSettings.iOS.appleEnableAutomaticSigning = false;
        PlayerSettings.statusBarHidden = true;
        PlayerSettings.accelerometerFrequency = 0;
        bool portrait = orientation == "portrait", auto = orientation == "auto";
        PlayerSettings.defaultInterfaceOrientation = portrait ? UIOrientation.Portrait : UIOrientation.AutoRotation;
        PlayerSettings.allowedAutorotateToLandscapeLeft = !portrait;
        PlayerSettings.allowedAutorotateToLandscapeRight = !portrait;
        PlayerSettings.allowedAutorotateToPortrait = portrait || auto;
        PlayerSettings.allowedAutorotateToPortraitUpsideDown = false;
        try { PlayerSettings.SplashScreen.show = false; PlayerSettings.SplashScreen.showUnityLogo = false; }
        catch (Exception e) { Debug.LogWarning("[ForgeShellBuild] splash: " + e.Message); }
        PlayerSettings.enableInternalProfiler = false;
        PlayerSettings.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
        PlayerSettings.SetStackTraceLogType(LogType.Warning, StackTraceLogType.None);
        PlayerSettings.SetStackTraceLogType(LogType.Error, StackTraceLogType.ScriptOnly);
        PlayerSettings.SetStackTraceLogType(LogType.Exception, StackTraceLogType.ScriptOnly);
        PlayerSettings.usePlayerLog = true;
        SetProjectSetting("activeInputHandler", int.Parse(Env("FORGE_INPUT", "0")));

        int plugins = Directory.Exists(PluginDir) ? Directory.GetFiles(PluginDir, "*.dll").Length : 0;
        Debug.Log($"[ForgeShellBuild] Unity {Application.unityVersion}, {plugins} game/forge assemblies");
        if (plugins == 0) Debug.LogWarning("[ForgeShellBuild] no assemblies in " + PluginDir + " - building an empty shell");

        var opts = new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = outDir,
            target = BuildTarget.iOS,
            targetGroup = BuildTargetGroup.iOS,
            options = BuildOptions.None,
        };
        var report = BuildPipeline.BuildPlayer(opts);
        Debug.Log("[ForgeShellBuild] result: " + report.summary.result + " errors=" + report.summary.totalErrors);
        if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
        {
            // keep what IL2CPP choked on for the PRIVATE repo (it is game code: never publish it)
            string dbg = Environment.GetEnvironmentVariable("SHELL_DEBUG_OUT");
            foreach (var staged in new[] { "Library/Bee/artifacts/iOS/ManagedStripped", "Temp/StagingArea/Data/Managed" })
            {
                if (string.IsNullOrEmpty(dbg) || !Directory.Exists(staged)) continue;
                Directory.CreateDirectory(dbg);
                foreach (var f in Directory.GetFiles(staged, "*.dll"))
                    File.Copy(f, Path.Combine(dbg, Path.GetFileName(f)), true);
            }
            EditorApplication.Exit(1);
        }
    }

    // Unity only accepts digits and dots in bundleVersion; the real string goes into the plist afterwards.
    static string NumericVersion(string v)
    {
        var parts = v.Split('.').Select(p => new string(p.TakeWhile(char.IsDigit).ToArray())).Where(p => p.Length > 0).Take(3).ToArray();
        return parts.Length == 0 ? "1.0" : string.Join(".", parts);
    }

    // Scenes and prefabs in the game data reference types the build cannot see, and many libraries create types
    // through reflection: keep every game assembly whole.
    static void WriteLinkXml()
    {
        var sb = new StringBuilder("<linker>\n");
        if (Directory.Exists(PluginDir))
            foreach (var f in Directory.GetFiles(PluginDir, "*.dll").OrderBy(x => x))
                sb.Append($"  <assembly fullname=\"{Path.GetFileNameWithoutExtension(f)}\" preserve=\"all\"/>\n");
        sb.Append("</linker>\n");
        File.WriteAllText("Assets/link.xml", sb.ToString());
        AssetDatabase.ImportAsset("Assets/link.xml");
    }

    static void SetProjectSetting(string name, int value)
    {
        var asset = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/ProjectSettings.asset").FirstOrDefault();
        if (asset == null) { Debug.LogWarning("[ForgeShellBuild] ProjectSettings.asset not found"); return; }
        var so = new SerializedObject(asset);
        var p = so.FindProperty(name);
        if (p == null) { Debug.LogWarning("[ForgeShellBuild] project setting missing: " + name); return; }
        p.intValue = value;
        so.ApplyModifiedPropertiesWithoutUndo();
    }

    [PostProcessBuild(100)]
    public static void OnPostprocess(BuildTarget target, string path)
    {
        if (target != BuildTarget.iOS) return;
        string product = Env("FORGE_PRODUCT", "Game");
        string orientation = Env("FORGE_ORIENTATION", "landscape");

        // ---- Info.plist ----
        string plistPath = Path.Combine(path, "Info.plist");
        var plist = new PlistDocument();
        plist.ReadFromFile(plistPath);
        var root = plist.root;
        root.SetString("CFBundleDisplayName", product);
        root.SetString("CFBundleShortVersionString", Env("FORGE_VERSION", "1.0"));   // Application.version
        root.SetBoolean("UIFileSharingEnabled", true);            // Documents (logs, layout, saves) in the Files app
        root.SetBoolean("LSSupportsOpeningDocumentsInPlace", true);
        root.SetBoolean("UISupportsDocumentBrowser", true);
        root.SetBoolean("CADisableMinimumFrameDurationOnPhone", true);   // 120 Hz on ProMotion
        root.SetBoolean("UIRequiresFullScreen", true);
        root.SetBoolean("UIStatusBarHidden", true);
        root.SetBoolean("ITSAppUsesNonExemptEncryption", false);
        root.SetBoolean("GCSupportsControllerUserInteraction", true);
        root.SetBoolean("GCSupportsGameMode", true);
        var gc = root.CreateArray("GCSupportedGameControllers");
        gc.AddDict().SetString("ProfileName", "ExtendedGamepad");
        var o = root.CreateArray("UISupportedInterfaceOrientations");
        if (orientation != "portrait") { o.AddString("UIInterfaceOrientationLandscapeRight"); o.AddString("UIInterfaceOrientationLandscapeLeft"); }
        if (orientation != "landscape") o.AddString("UIInterfaceOrientationPortrait");
        plist.WriteToFile(plistPath);

        // ---- native console output -> Documents/forge-native.log (previous run: -prev), so a failure before any
        // managed code runs (data loading, IL2CPP init) still leaves a log ----
        string mainPath = Path.Combine(path, "MainApp", "main.mm");
        if (!File.Exists(mainPath)) mainPath = Path.Combine(path, "Classes", "main.mm");
        string main = File.ReadAllText(mainPath);
        const string hook = "static void ForgeRedirectNativeLog()";
        if (!main.Contains(hook))
        {
            string fn = hook + @"
{
    NSString* docs = [NSSearchPathForDirectoriesInDomains(NSDocumentDirectory, NSUserDomainMask, YES) firstObject];
    if (docs == nil) return;
    NSString* cur = [docs stringByAppendingPathComponent: @""forge-native.log""];
    NSString* prev = [docs stringByAppendingPathComponent: @""forge-native-prev.log""];
    NSFileManager* fm = [NSFileManager defaultManager];
    [fm removeItemAtPath: prev error: nil];
    [fm moveItemAtPath: cur toPath: prev error: nil];
    if (freopen([cur fileSystemRepresentation], ""w"", stderr) != NULL)
    {
        setvbuf(stderr, NULL, _IONBF, 0);
        dup2(fileno(stderr), fileno(stdout));
        setvbuf(stdout, NULL, _IOLBF, 0);
    }
}

";
            int at = main.IndexOf("int main(", StringComparison.Ordinal);
            if (at < 0) throw new BuildFailedException("main() not found in " + mainPath);
            main = main.Insert(at, fn);
            int brace = main.IndexOf('{', main.IndexOf("int main(", StringComparison.Ordinal));
            main = main.Insert(brace + 1, "\n    ForgeRedirectNativeLog();");
            if (!main.Contains("#include <stdio.h>")) main = "#include <stdio.h>\n#include <unistd.h>\n" + main;
            File.WriteAllText(mainPath, main);
        }

        // ---- Xcode project: frameworks, unsigned (sideloaders sign it; CI fakesigns with ldid for TrollStore) ----
        string projPath = PBXProject.GetPBXProjectPath(path);
        var proj = new PBXProject();
        proj.ReadFromFile(projPath);
        string mainTarget = proj.GetUnityMainTargetGuid(), fw = proj.GetUnityFrameworkTargetGuid();
        foreach (var f in new[] { "GameController.framework", "AVFoundation.framework", "AudioToolbox.framework" })
            proj.AddFrameworkToProject(fw, f, false);
        proj.AddBuildProperty(fw, "OTHER_LDFLAGS", "-lc++");
        foreach (var guid in new[] { mainTarget, fw })
        {
            proj.SetBuildProperty(guid, "CODE_SIGNING_ALLOWED", "NO");
            proj.SetBuildProperty(guid, "CODE_SIGNING_REQUIRED", "NO");
            proj.SetBuildProperty(guid, "CODE_SIGN_IDENTITY", "");
            proj.SetBuildProperty(guid, "IPHONEOS_DEPLOYMENT_TARGET", "15.0");
            proj.SetBuildProperty(guid, "ENABLE_BITCODE", "NO");
            proj.AddBuildProperty(guid, "WARNING_CFLAGS", "-Wno-error");
            proj.SetBuildProperty(guid, "GCC_TREAT_WARNINGS_AS_ERRORS", "NO");
        }
        proj.WriteToFile(projPath);
        Debug.Log("[ForgeShellBuild] Xcode project post-processed");
    }
}
