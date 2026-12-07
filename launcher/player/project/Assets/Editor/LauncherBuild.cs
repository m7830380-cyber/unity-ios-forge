using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Callbacks;
using UnityEditor.iOS.Xcode;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// Builds the launcher player: the stock Unity 2020.3 iOS (IL2CPP) player, with libil2cpp and the generated
// IL2CPP code taken out of the Xcode project and replaced by the il2cpp->Mono shim + Unity's Mono (JIT).
// Environment (set by .github/workflows/launcher.yml):
//   LAUNCHER_OUT   Xcode project output dir
//   MONO_IOS_DIR   extracted mono-ios release (lib/*.a, include/mono-2.0)
//   FORGE_SHIM     launcher/player/shim/il2cpp_mono.cpp
//   FORGE_APP      launcher/player/host/ForgeHost.mm (the launcher app: replaces MainApp/main.mm; no Unity in it)
//   FORGE_ENGINE   launcher/player/host/ForgeEngine.mm (engine side: Unity app controller for embedded start)
//   FORGE_ENGINE_LINE / FORGE_ENGINE_ACCEPTS  the engine line ("2020.3") and the game lines it runs ("2019.4 ... 2020.3")
//   FORGE_MANAGED  dir with the launcher's managed code (ForgeConvert.dll + deps, classdata.tpk, ForgeShim/ForgeTouch)
public static class LauncherBuild
{
    const string ScenePath = "Assets/Scenes/Boot.unity";

    static string Env(string k, string d = null)
    {
        var v = Environment.GetEnvironmentVariable(k);
        return string.IsNullOrEmpty(v) ? d : v;
    }

    static void Log(string m) { Debug.Log("[LauncherBuild] " + m); }

    public static void Build()
    {
        EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.iOS, BuildTarget.iOS);
        MakeScene();

        var g = BuildTargetGroup.iOS;
        PlayerSettings.companyName = "Forge";
        PlayerSettings.productName = "Forge";
        PlayerSettings.bundleVersion = "0.1";
        PlayerSettings.iOS.buildNumber = Env("GITHUB_RUN_NUMBER", "1");
        PlayerSettings.SetApplicationIdentifier(g, "com.forge.launcher");
        PlayerSettings.SetScriptingBackend(g, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetApiCompatibilityLevel(g, ApiCompatibilityLevel.NET_4_6);
        PlayerSettings.SetManagedStrippingLevel(g, ManagedStrippingLevel.Low);
        PlayerSettings.SetIl2CppCompilerConfiguration(g, Il2CppCompilerConfiguration.Release);
        PlayerSettings.stripEngineCode = false;          // every engine class registered: game data may use any
        PlayerSettings.allowUnsafeCode = true;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.iOS, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.iOS, new[] { GraphicsDeviceType.Metal });
        PlayerSettings.colorSpace = ColorSpace.Linear;
        PlayerSettings.MTRendering = true;
        PlayerSettings.iOS.targetOSVersionString = "15.0";
        PlayerSettings.iOS.sdkVersion = iOSSdkVersion.DeviceSDK;
        PlayerSettings.iOS.targetDevice = iOSTargetDevice.iPhoneAndiPad;
        PlayerSettings.iOS.requiresFullScreen = true;
        PlayerSettings.iOS.hideHomeButton = true;
        PlayerSettings.iOS.appleEnableAutomaticSigning = false;
        PlayerSettings.iOS.scriptCallOptimization = ScriptCallOptimizationLevel.SlowAndSafe;
        PlayerSettings.statusBarHidden = true;
        PlayerSettings.defaultInterfaceOrientation = UIOrientation.AutoRotation;
        PlayerSettings.allowedAutorotateToLandscapeLeft = true;
        PlayerSettings.allowedAutorotateToLandscapeRight = true;
        PlayerSettings.allowedAutorotateToPortrait = false;
        PlayerSettings.allowedAutorotateToPortraitUpsideDown = false;
        try { PlayerSettings.SplashScreen.show = false; } catch (Exception e) { Log("splash: " + e.Message); }
        PlayerSettings.usePlayerLog = true;
        PlayerSettings.enableCrashReportAPI = false;     // its signal handlers would sit in front of Mono's
        PlayerSettings.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
        PlayerSettings.SetStackTraceLogType(LogType.Exception, StackTraceLogType.ScriptOnly);

        Log("Unity " + Application.unityVersion);
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = Env("LAUNCHER_OUT", "Build/iOS"),
            target = BuildTarget.iOS,
            targetGroup = g,
            options = BuildOptions.None,
        });
        Log("result: " + report.summary.result + " errors=" + report.summary.totalErrors);
        if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
            EditorApplication.Exit(1);
    }

    static void MakeScene()
    {
        Directory.CreateDirectory("Assets/Scenes");
        var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        var cam = Camera.main;
        cam.transform.position = new Vector3(0, 3, -8);
        cam.transform.rotation = Quaternion.Euler(15, 0, 0);
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.12f, 0.14f, 0.2f);

        var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
        ground.transform.localScale = new Vector3(2, 1, 2);
        var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        cube.transform.position = new Vector3(0, 1.5f, 0);
        UnityEngine.Object.DestroyImmediate(cube.GetComponent<BoxCollider>());
        var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        ball.transform.localScale = Vector3.one * 0.6f;
        ball.AddComponent<Rigidbody>();
        ball.SetActive(false);

        var probeType = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("ForgeProbe")).FirstOrDefault(t => t != null);
        if (probeType == null) throw new Exception("ForgeProbe script not compiled");
        var probe = new GameObject("Probe").AddComponent(probeType);
        var so = new SerializedObject(probe);
        so.FindProperty("cube").objectReferenceValue = cube.transform;
        so.FindProperty("ball").objectReferenceValue = ball;
        so.ApplyModifiedPropertiesWithoutUndo();

        EditorSceneManager.SaveScene(scene, ScenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
    }

    // ------------------------------------------------------------------ Xcode project: IL2CPP out, Mono in
    [PostProcessBuild(100)]
    public static void OnPostprocess(BuildTarget target, string path)
    {
        if (target != BuildTarget.iOS) return;
        string monoDir = Env("MONO_IOS_DIR") ?? throw new Exception("MONO_IOS_DIR not set");
        string shim = Env("FORGE_SHIM") ?? throw new Exception("FORGE_SHIM not set");

        // 1. IL2CPP runtime + generated code: emptied (files stay in the project, compile to nothing).
        //    UnityClassRegistration.cpp is engine class/module registration and stays.
        int emptied = 0;
        foreach (var dir in new[] { "Libraries/libil2cpp", "Classes/Native", "Il2CppOutputProject" })
        {
            string d = Path.Combine(path, dir);
            if (!Directory.Exists(d)) continue;
            foreach (var f in Directory.GetFiles(d, "*", SearchOption.AllDirectories))
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (ext != ".cpp" && ext != ".c" && ext != ".mm" && ext != ".m" && ext != ".s") continue;
                string name = Path.GetFileName(f);
                if (name == "UnityClassRegistration.cpp" || name == "UnityICallRegistration.cpp") continue;
                File.WriteAllText(f, "");
                emptied++;
            }
        }
        Log("IL2CPP sources emptied: " + emptied);

        // 2. Mono: static lib + headers + the shim
        string monoOut = Path.Combine(path, "Libraries", "ForgeMono");
        Directory.CreateDirectory(monoOut);
        File.Copy(Path.Combine(monoDir, "lib", "libmonobdwgc-2.0.a"), Path.Combine(monoOut, "libmonobdwgc-2.0.a"), true);
        string monoNative = Path.Combine(monoDir, "lib", "libmono-native.a");
        bool hasNative = File.Exists(monoNative);
        if (hasNative) File.Copy(monoNative, Path.Combine(monoOut, "libmono-native.a"), true);
        Log("libmono-native: " + (hasNative ? "linked" : "not in this Mono (2020.3)"));
        CopyDir(Path.Combine(monoDir, "include", "mono-2.0"), Path.Combine(monoOut, "include"));
        File.Copy(shim, Path.Combine(monoOut, "il2cpp_mono.cpp"), true);

        string projPath = PBXProject.GetPBXProjectPath(path);
        var proj = new PBXProject();
        proj.ReadFromFile(projPath);
        string app = proj.GetUnityMainTargetGuid(), fw = proj.GetUnityFrameworkTargetGuid();
        // The shim is compiled outside Xcode (CI step "Shim") into libforgeshim.a: the project's Prefix.pch pulls in
        // libil2cpp headers whose il2cpp_* declarations clash with the shim's Mono-typed definitions.
        proj.AddBuildProperty(fw, "OTHER_LDFLAGS", "-Wl,-force_load,$(SRCROOT)/Libraries/ForgeMono/libforgeshim.a");
        proj.AddBuildProperty(fw, "OTHER_LDFLAGS", "-Wl,-force_load,$(SRCROOT)/Libraries/ForgeMono/libforgenative.a");
        proj.AddBuildProperty(fw, "OTHER_LDFLAGS", "$(SRCROOT)/Libraries/ForgeMono/libmonobdwgc-2.0.a");
        if (hasNative)
        {
            // loaded by name (dlsym) only, so nothing references it: force_load keeps every SystemNative_* export
            // one token each: AddBuildProperty drops a value that is already present (a second "-force_load")
            proj.AddBuildProperty(fw, "OTHER_LDFLAGS", "-Wl,-force_load,$(SRCROOT)/Libraries/ForgeMono/libmono-native.a");
            proj.AddBuildProperty(fw, "OTHER_LDFLAGS", "-Wl,-framework,GSS");
        }
        proj.AddBuildProperty(fw, "OTHER_LDFLAGS", "-liconv");
        proj.AddBuildProperty(fw, "OTHER_LDFLAGS", "-lz");
        proj.AddBuildProperty(fw, "OTHER_LDFLAGS", "-lc++");
        foreach (var guid in new[] { app, fw })
        {
            proj.SetBuildProperty(guid, "CODE_SIGNING_ALLOWED", "NO");
            proj.SetBuildProperty(guid, "CODE_SIGNING_REQUIRED", "NO");
            proj.SetBuildProperty(guid, "CODE_SIGN_IDENTITY", "");
            proj.SetBuildProperty(guid, "IPHONEOS_DEPLOYMENT_TARGET", "15.0");
            proj.SetBuildProperty(guid, "ENABLE_BITCODE", "NO");
            proj.SetBuildProperty(guid, "GCC_TREAT_WARNINGS_AS_ERRORS", "NO");
            proj.AddBuildProperty(guid, "WARNING_CFLAGS", "-Wno-error");
        }

        // 3. Mono runtime files in the app bundle: class libraries + config from this editor's Mono, iOS UnityEngine
        //    modules (unstripped, the managed side of exactly this player build).
        string rt = Path.Combine(path, "MonoRuntime");
        string managed = Path.Combine(rt, "Managed");
        Directory.CreateDirectory(managed);
        string mbe = Path.Combine(EditorApplication.applicationContentsPath, "MonoBleedingEdge");
        string bcl = new[] { "unityjit-macos", "unityjit", "4.5" }.Select(p => Path.Combine(mbe, "lib", "mono", p))
            .FirstOrDefault(p => File.Exists(Path.Combine(p, "mscorlib.dll")));
        // newer editors moved the profile: search the whole editor for a full (non-facade, non-api) mscorlib
        if (bcl == null)
            bcl = Directory.GetFiles(EditorApplication.applicationContentsPath, "mscorlib.dll", SearchOption.AllDirectories)
                .Select(Path.GetDirectoryName)
                .Where(d => !d.Contains("-api") && !d.Contains("Facades") && !d.Contains("/ref") && File.Exists(Path.Combine(d, "System.dll")))
                .OrderBy(d => d.Contains("unityjit-macos") ? 0 : d.Contains("unityjit") ? 1 : d.Contains("4.5") ? 2 : 3).FirstOrDefault();
        if (bcl == null) throw new Exception("no Mono class library profile in " + mbe);
        // Unity 6000.3+: MonoBleedingEdge moved under Resources/Scripting; it is the dir above lib/mono/<profile>
        if (!Directory.Exists(Path.Combine(mbe, "etc")))
            mbe = Path.GetFullPath(Path.Combine(bcl, "..", "..", ".."));
        Debug.Log("[LauncherBuild] class libraries: " + bcl);
        int nb = 0;
        foreach (var f in Directory.GetFiles(bcl, "*.dll")) { File.Copy(f, Path.Combine(managed, Path.GetFileName(f)), true); nb++; }
        string facades = Path.Combine(bcl, "Facades");
        if (Directory.Exists(facades))
            foreach (var f in Directory.GetFiles(facades, "*.dll"))
                if (!File.Exists(Path.Combine(managed, Path.GetFileName(f)))) { File.Copy(f, Path.Combine(managed, Path.GetFileName(f))); nb++; }
        if (Directory.Exists(Path.Combine(mbe, "etc")))
            CopyDir(Path.Combine(mbe, "etc"), Path.Combine(rt, "etc"));
        else
            Log("no MonoBleedingEdge/etc in " + mbe + ": Mono config skipped");
        string engine = Path.Combine(BuildPipeline.GetPlaybackEngineDirectory(BuildTarget.iOS, BuildOptions.None),
            "Variations", "il2cpp", "Releasearm64_managed");
        int ne = 0;
        foreach (var f in Directory.GetFiles(engine, "*.dll")) { File.Copy(f, Path.Combine(managed, Path.GetFileName(f)), true); ne++; }
        Log($"Mono runtime: {nb} class library assemblies from {Path.GetFileName(bcl)}, {ne} UnityEngine modules");
        string rtGuid = proj.AddFolderReference("MonoRuntime", "MonoRuntime", PBXSourceTree.Source);
        proj.AddFileToBuild(app, rtGuid);

        // 4. The player's own script assemblies (IL, not IL2CPP output) go where game assemblies will go: Data/Managed
        string gameManaged = Path.Combine(path, "Data", "Managed");
        Directory.CreateDirectory(gameManaged);
        int ns = 0;
        foreach (var src in new[] { "Library/PlayerScriptAssemblies", "Temp/StagingArea/Data/Managed" })
        {
            if (!Directory.Exists(src)) continue;
            foreach (var f in Directory.GetFiles(src, "*.dll"))
            {
                string n = Path.GetFileName(f);
                if (n.StartsWith("UnityEngine") || File.Exists(Path.Combine(managed, n))) continue;
                if (File.Exists(Path.Combine(gameManaged, n))) continue;
                File.Copy(f, Path.Combine(gameManaged, n));
                ns++;
            }
        }
        Log("script assemblies in Data/Managed: " + ns);

        // 5. the engine's managed code (importer, touch layer) in MonoRuntime/Forge, its app controller in the framework
        string forgeOut = Path.Combine(rt, "Forge");
        string forgeIn = Env("FORGE_MANAGED") ?? throw new Exception("FORGE_MANAGED not set");
        CopyDir(forgeIn, forgeOut);
        Log("MonoRuntime/Forge: " + string.Join(" ", Directory.GetFiles(forgeOut).Select(Path.GetFileName)));
        string engineSrc = Env("FORGE_ENGINE") ?? throw new Exception("FORGE_ENGINE not set");
        File.Copy(engineSrc, Path.Combine(path, "Classes", "ForgeEngine.mm"), true);
        proj.AddFileToBuildWithFlags(fw, proj.AddFile("Classes/ForgeEngine.mm", "Classes/ForgeEngine.mm", PBXSourceTree.Source), "-fobjc-arc");
        PatchDataBundleDir(path);

        // 6. the launcher app = the main executable: Unity's main.mm replaced by ForgeHost.mm. It must not link
        //    UnityFramework (that would load the built-in engine at launch): it loads an engine itself, on demand.
        string appSrc = Env("FORGE_APP") ?? throw new Exception("FORGE_APP not set");
        string mainRel = File.Exists(Path.Combine(path, "MainApp", "main.mm")) ? "MainApp/main.mm" : "Classes/main.mm";
        File.Copy(appSrc, Path.Combine(path, mainRel), true);
        string mainGuid = proj.FindFileGuidByProjectPath(mainRel);
        if (mainGuid == null) throw new Exception(mainRel + " not in the Xcode project");
        proj.SetCompileFlagsForFile(app, mainGuid, new System.Collections.Generic.List<string> { "-fobjc-arc" });
        proj.AddBuildProperty(app, "OTHER_LDFLAGS", "$(SRCROOT)/Libraries/ForgeMono/libforgehost.a");
        proj.AddBuildProperty(app, "OTHER_LDFLAGS", "-lz");
        proj.AddBuildProperty(app, "OTHER_LDFLAGS", "-lc++");
        proj.AddBuildProperty(app, "OTHER_LDFLAGS", "-Wl,-dead_strip_dylibs");
        foreach (var f in new[] { "UIKit", "Foundation", "CoreGraphics", "QuartzCore", "PhotosUI", "GameController" })
            proj.AddBuildProperty(app, "OTHER_LDFLAGS", "-Wl,-framework," + f);
        Log("launcher app: " + mainRel + " <- " + Path.GetFileName(appSrc));

        proj.WriteToFile(projPath);
        // Unity 2020.3 sets GCC_THUMB_SUPPORT = NO; Xcode 16 turns that into -mno-thumb, which clang rejects for arm64.
        File.WriteAllText(projPath, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(projPath),
            @"^\s*GCC_THUMB_SUPPORT = [^;]*;\r?\n", "", System.Text.RegularExpressions.RegexOptions.Multiline));

        // 5. Info.plist: Files-app access to Documents (logs now, game imports later)
        string plistPath = Path.Combine(path, "Info.plist");
        var plist = new PlistDocument();
        plist.ReadFromFile(plistPath);
        plist.root.SetString("CFBundleDisplayName", "ReForge");
        plist.root.SetBoolean("UIFileSharingEnabled", true);
        plist.root.SetBoolean("LSSupportsOpeningDocumentsInPlace", true);
        plist.root.SetBoolean("CADisableMinimumFrameDurationOnPhone", true);
        plist.root.SetBoolean("UIApplicationSupportsIndirectInputEvents", true);
        // the launcher rotates freely (Settings → Appearance); a game's orientation is set by its touch layer at boot
        foreach (var key in new[] { "UISupportedInterfaceOrientations", "UISupportedInterfaceOrientations~ipad" })
        {
            var o = plist.root.CreateArray(key);
            o.AddString("UIInterfaceOrientationPortrait");
            o.AddString("UIInterfaceOrientationLandscapeLeft");
            o.AddString("UIInterfaceOrientationLandscapeRight");
        }
        string line = Env("FORGE_ENGINE_LINE") ?? string.Join(".", Application.unityVersion.Split('.').Take(2));
        plist.root.SetString("ForgeEngineLine", line);
        plist.root.SetString("ForgeEngineUnity", Application.unityVersion);
        plist.root.SetString("ForgeEngineAccepts", Env("FORGE_ENGINE_ACCEPTS") ?? line);
        plist.WriteToFile(plistPath);
        Log("Xcode project post-processed");
    }

    // UnityDataBundleDir() is the folder that contains Data/ (the .app). The launcher points it at the chosen game's
    // folder: the trampoline's definition is renamed and wrapped by one that returns $FORGE_DATA_ROOT when set.
    static void PatchDataBundleDir(string path)
    {
        var def = new System.Text.RegularExpressions.Regex(@"(const\s+char\s*\*\s*)UnityDataBundleDir(\s*\(\s*(void)?\s*\)\s*\{)");
        foreach (var f in Directory.GetFiles(Path.Combine(path, "Classes"), "*.*", SearchOption.AllDirectories))
        {
            string ext = Path.GetExtension(f);
            if (ext != ".mm" && ext != ".m" && ext != ".cpp" && ext != ".c") continue;
            string src = File.ReadAllText(f);
            if (!def.IsMatch(src)) continue;
            src = def.Replace(src, "$1ForgeOrigUnityDataBundleDir$2", 1);
            src += @"

// Forge launcher: the game folder chosen in the launcher UI (contains Data/), else the app bundle
extern ""C"" const char* UnityDataBundleDir()
{
    const char* forge = getenv(""FORGE_DATA_ROOT"");
    return (forge && *forge) ? forge : ForgeOrigUnityDataBundleDir();
}
";
            if (!src.Contains("#include <stdlib.h>")) src = "#include <stdlib.h>\n" + src;
            File.WriteAllText(f, src);
            Log("UnityDataBundleDir redirect in " + f.Substring(path.Length + 1));
            return;
        }
        throw new Exception("UnityDataBundleDir() definition not found in Classes/");
    }

    static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var d in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(d.Replace(src, dst));
        foreach (var f in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
            File.Copy(f, f.Replace(src, dst), true);
    }
}
