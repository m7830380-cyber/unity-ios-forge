using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

// Builds the converter test game: a Windows x64 Mono player whose data is packed into data.unity3d (LZ4HC), with
// generated textures (DXT1/DXT5/BC5 normal map/crunched/RGBA32/large mipmapped), the Standard + Unlit + a custom
// shader (built-in pipeline) or URP Lit/Unlit (FORGE_PIPELINE=urp), legacy UI text, a WAV clip and a script doing file IO.
//   Unity -batchmode -projectPath testgame/project -executeMethod TestGameBuild.Build   (env FORGE_OUT, FORGE_PIPELINE)
public static class TestGameBuild
{
    static void Log(string s) => Debug.Log("[TestGameBuild] " + s);

    public static void Build()
    {
        try { DoBuild(); EditorApplication.Exit(0); }
        catch (Exception e) { Debug.LogError("[TestGameBuild] FAILED: " + e); EditorApplication.Exit(1); }
    }

    static void DoBuild()
    {
        string outDir = Environment.GetEnvironmentVariable("FORGE_OUT") ?? Path.GetFullPath("../build");
        bool urp = Environment.GetEnvironmentVariable("FORGE_PIPELINE") == "urp";
        Directory.CreateDirectory("Assets/Textures");
        Directory.CreateDirectory("Assets/Materials");
        Directory.CreateDirectory("Assets/Scenes");
        Directory.CreateDirectory("Assets/Audio");

        if (urp) SetupUrp();

        // ---- textures
        var albedo = Tex("albedo", 512, (x, y) => new Color((x / 32 + y / 32) % 2 == 0 ? 0.9f : 0.3f, x / 512f, y / 512f, 1), TextureImporterCompression.Compressed, false);
        var alpha = Tex("alpha", 256, (x, y) => new Color(1, 0.5f, 0.2f, Mathf.Abs(Mathf.Sin(x * 0.05f) * Mathf.Cos(y * 0.05f))), TextureImporterCompression.Compressed, false, alphaTex: true);
        var normal = Tex("normal", 256, (x, y) => { float a = Mathf.Sin(x * 0.2f) * 0.5f; return new Color(0.5f + a * 0.5f, 0.5f, 1, 1); }, TextureImporterCompression.CompressedHQ, false, normalMap: true);
        var crunched = Tex("crunched", 512, (x, y) => Color.HSVToRGB((x + y) / 1024f, 0.7f, 0.9f), TextureImporterCompression.Compressed, true);
        var raw = Tex("raw", 128, (x, y) => new Color(x / 128f, 1 - y / 128f, 0.5f, 1), TextureImporterCompression.Uncompressed, false);
        var big = Tex("big", 2048, (x, y) => new Color(Mathf.PerlinNoise(x * 0.01f, y * 0.01f), Mathf.PerlinNoise(x * 0.02f + 5, y * 0.02f), 0.4f, 1), TextureImporterCompression.CompressedHQ, false);

        // ---- materials
        Shader lit = Shader.Find(urp ? "Universal Render Pipeline/Lit" : "Standard");
        Shader unlit = Shader.Find(urp ? "Universal Render Pipeline/Unlit" : "Unlit/Texture");
        Shader trans = Shader.Find(urp ? "Universal Render Pipeline/Unlit" : "Unlit/Transparent");
        Shader custom = urp ? null : Shader.Find("Forge/Test");
        if (!lit || !unlit || !trans) throw new Exception("missing shaders: " + lit + " " + unlit + " " + trans);
        string mainTex = urp ? "_BaseMap" : "_MainTex";
        Material M(string name, Shader sh, Texture2D t, Action<Material> extra = null)
        {
            var m = new Material(sh);
            if (t) m.SetTexture(mainTex, t);
            extra?.Invoke(m);
            AssetDatabase.CreateAsset(m, $"Assets/Materials/{name}.mat");
            return m;
        }
        var mLit = M("lit", lit, albedo, m => { m.SetTexture("_BumpMap", normal); m.EnableKeyword("_NORMALMAP"); m.SetFloat(urp ? "_Smoothness" : "_Glossiness", 0.6f); });
        var mGround = M("ground", lit, big);
        var mUnlit = M("unlit", unlit, crunched);
        var mRaw = M("raw", unlit, raw);
        var mTrans = M("trans", trans, alpha, m =>
        {
            if (!urp) return;
            m.SetFloat("_Surface", 1); m.SetFloat("_Blend", 0);
            m.SetOverrideTag("RenderType", "Transparent"); m.renderQueue = (int)RenderQueue.Transparent;
            m.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha); m.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha); m.SetFloat("_ZWrite", 0);
            m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        });
        var mCustom = custom ? M("custom", custom, albedo, m => { m.SetTexture("_Detail", crunched); m.EnableKeyword("FORGE_STRIPES"); }) : null;

        // ---- audio: a generated 1 s tone (Vorbis-compressed into a .resource on build)
        string wav = "Assets/Audio/tone.wav";
        WriteWav(wav, 44100, 1.0f);
        AssetDatabase.ImportAsset(wav);
        var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(wav);

        // ---- scene
        var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
        var cam = Camera.main;
        cam.transform.position = new Vector3(0, 2.2f, -7);
        cam.transform.LookAt(new Vector3(0, 0.8f, 0));
        cam.backgroundColor = new Color(0.12f, 0.14f, 0.2f);
        RenderSettings.fog = true;
        RenderSettings.fogColor = new Color(0.12f, 0.14f, 0.2f);
        RenderSettings.fogDensity = 0.03f;

        var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
        ground.transform.localScale = new Vector3(3, 1, 3);
        ground.GetComponent<Renderer>().sharedMaterial = mGround;
        var spin = new[]
        {
            Prim(PrimitiveType.Cube, new Vector3(-3, 1, 0), mLit),
            Prim(PrimitiveType.Sphere, new Vector3(-1, 1, 0), mUnlit),
            Prim(PrimitiveType.Cylinder, new Vector3(1, 1, 0), mRaw),
            Prim(PrimitiveType.Cube, new Vector3(3, 1, 0), mTrans),
            mCustom ? Prim(PrimitiveType.Sphere, new Vector3(0, 2.6f, 1), mCustom) : null,
        }.Where(t => t).ToArray();

        var canvasGo = new GameObject("Canvas", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        canvasGo.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
        canvasGo.GetComponent<CanvasScaler>().uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        var textGo = new GameObject("Status", typeof(RectTransform), typeof(Text));
        textGo.transform.SetParent(canvasGo.transform, false);
        var rt = textGo.GetComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 1); rt.anchorMax = new Vector2(1, 1); rt.pivot = new Vector2(0.5f, 1);
        rt.sizeDelta = new Vector2(-40, 120); rt.anchoredPosition = new Vector2(0, -20);
        var text = textGo.GetComponent<Text>();
        text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        text.fontSize = 32; text.color = Color.white; text.text = "Forge test game";

        var game = new GameObject("Game");
        var tg = game.AddComponent<ForgeTestGame>();
        tg.status = text; tg.spin = System.Array.ConvertAll(spin, g => g.transform);
        var src = game.AddComponent<AudioSource>();
        src.clip = clip; src.loop = true; src.volume = 0.15f; src.playOnAwake = true;

        string scenePath = "Assets/Scenes/Main.unity";
        EditorSceneManager.SaveScene(scene, scenePath);
        EditorSceneManager.SaveScene(scene, "Assets/Scenes/Second.unity", true);   // for a scene AssetBundle
        AssetDatabase.SaveAssets();

        // ---- player
        PlayerSettings.productName = "ForgeTest";
        PlayerSettings.companyName = "Forge";
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.Direct3D11 });
        PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
        Directory.CreateDirectory(outDir);
        var opts = new BuildPlayerOptions
        {
            scenes = new[] { scenePath },
            locationPathName = Path.Combine(outDir, "ForgeTest.exe"),
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.CompressWithLz4HC,
        };
        var report = BuildPipeline.BuildPlayer(opts);
        Log($"build {report.summary.result}, {report.summary.totalSize / 1024} KB, {report.summary.totalErrors} errors");
        if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded) throw new Exception("player build failed");
        string data = Path.Combine(outDir, "ForgeTest_Data");
        Log("data: " + string.Join(" ", Directory.GetFiles(data).Select(Path.GetFileName)));

        // ---- AssetBundles in the game's own folder (like games that load them by path): LZMA and LZ4, assets + a scene
        Directory.CreateDirectory("Assets/Bundled");
        var mesh = new Mesh { name = "bundled_grid" };
        var verts = new Vector3[64 * 64]; var uvs = new Vector2[verts.Length];
        for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++) { verts[y * 64 + x] = new Vector3(x * 0.1f, Mathf.Sin(x * 0.3f) * 0.2f, y * 0.1f); uvs[y * 64 + x] = new Vector2(x / 63f, y / 63f); }
        var tris = new System.Collections.Generic.List<int>();
        for (int y = 0; y < 63; y++) for (int x = 0; x < 63; x++) { int i = y * 64 + x; tris.AddRange(new[] { i, i + 64, i + 1, i + 1, i + 64, i + 65 }); }
        mesh.vertices = verts; mesh.uv = uvs; mesh.triangles = tris.ToArray(); mesh.RecalculateNormals();
        AssetDatabase.CreateAsset(mesh, "Assets/Bundled/grid.asset");
        var gridGo = new GameObject("BundledGrid", typeof(MeshFilter), typeof(MeshRenderer));
        gridGo.GetComponent<MeshFilter>().sharedMesh = mesh;
        gridGo.GetComponent<MeshRenderer>().sharedMaterial = mLit;
        PrefabUtility.SaveAsPrefabAsset(gridGo, "Assets/Bundled/grid.prefab");
        UnityEngine.Object.DestroyImmediate(gridGo);
        AssetDatabase.SaveAssets();
        var builds = new[]
        {
            new AssetBundleBuild { assetBundleName = "things.unity3d", assetNames = new[] { "Assets/Bundled/grid.prefab", "Assets/Textures/big.png", "Assets/Materials/unlit.mat" } },
            new AssetBundleBuild { assetBundleName = "second.unity3d", assetNames = new[] { "Assets/Scenes/Second.unity" } },
        };
        foreach (var (dir, o) in new[] { ("Bundles", BuildAssetBundleOptions.None), ("BundlesLz4", BuildAssetBundleOptions.ChunkBasedCompression) })
        {
            string bd = Path.Combine(data, "Data", dir);
            Directory.CreateDirectory(bd);
            var man = BuildPipeline.BuildAssetBundles(bd, builds, o, BuildTarget.StandaloneWindows64);
            if (man == null) throw new Exception("bundle build failed: " + dir);
            foreach (var f in Directory.GetFiles(bd, "*.manifest")) File.Delete(f);
            Log($"bundles {dir}: " + string.Join(" ", Directory.GetFiles(bd).Select(f => Path.GetFileName(f) + "=" + new FileInfo(f).Length)));
        }
    }

    static GameObject Prim(PrimitiveType t, Vector3 p, Material m)
    {
        var g = GameObject.CreatePrimitive(t);
        g.transform.position = p;
        g.GetComponent<Renderer>().sharedMaterial = m;
        return g;
    }

    static Texture2D Tex(string name, int size, Func<int, int, Color> f, TextureImporterCompression comp, bool crunch,
                         bool normalMap = false, bool alphaTex = false)
    {
        var t = new Texture2D(size, size, TextureFormat.RGBA32, false);
        var px = new Color[size * size];
        for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) px[y * size + x] = f(x, y);
        t.SetPixels(px);
        string path = $"Assets/Textures/{name}.png";
        File.WriteAllBytes(path, t.EncodeToPNG());
        UnityEngine.Object.DestroyImmediate(t);
        AssetDatabase.ImportAsset(path);
        var imp = (TextureImporter)AssetImporter.GetAtPath(path);
        imp.textureType = normalMap ? TextureImporterType.NormalMap : TextureImporterType.Default;
        imp.textureCompression = comp;
        imp.crunchedCompression = crunch;
        imp.compressionQuality = 50;
        imp.alphaIsTransparency = alphaTex;
        imp.mipmapEnabled = size >= 256;
        imp.maxTextureSize = 2048;
        imp.SaveAndReimport();
        return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
    }

    static void WriteWav(string path, int rate, float seconds)
    {
        int n = (int)(rate * seconds);
        using (var w = new BinaryWriter(File.Create(path)))
        {
            w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + n * 2); w.Write(new[] { 'W', 'A', 'V', 'E' });
            w.Write(new[] { 'f', 'm', 't', ' ' }); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(n * 2);
            for (int i = 0; i < n; i++) w.Write((short)(Mathf.Sin(2 * Mathf.PI * 440 * i / rate) * 8000 * (1 - (float)i / n)));
        }
    }

    // URP without a compile-time reference (the package is only in the urp variant's manifest)
    static void SetupUrp()
    {
        var t = Type.GetType("UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset, Unity.RenderPipelines.Universal.Runtime");
        if (t == null) throw new Exception("URP package not found");
        var create = t.GetMethods().First(m => m.Name == "Create" && m.IsStatic);
        var args = create.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : null).ToArray();
        var asset = (RenderPipelineAsset)create.Invoke(null, args);
        // the renderer data is created in memory with the asset: persist it first so the asset's reference survives
        var rendererData = t.GetField("m_RendererDataList", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(asset) as Array;
        if (rendererData != null)
            foreach (UnityEngine.Object rd in rendererData)
                if (rd && !AssetDatabase.Contains(rd)) AssetDatabase.CreateAsset(rd, "Assets/URP_Renderer.asset");
        AssetDatabase.CreateAsset(asset, "Assets/URP.asset");
        GraphicsSettings.defaultRenderPipeline = asset;
        QualitySettings.renderPipeline = asset;
        AssetDatabase.SaveAssets();
        Log("URP pipeline asset set up");
    }
}
