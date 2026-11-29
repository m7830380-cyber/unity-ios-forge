using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;

// Boot test for the launcher player: proves the stock iOS player runs this script through the il2cpp->Mono
// shim (Mono JIT), and exercises rendering, physics, touch input and managed<->engine calls.
public class ForgeProbe : MonoBehaviour
{
    public Transform cube;
    public GameObject ball;

    [DllImport("__Internal")] static extern void forge_runtime_info(byte[] buf, UIntPtr n);

    string runtime = "?", info = "", bench = "";
    float fps, acc; int frames, balls;

    static int Fib(int n) { return n < 2 ? n : Fib(n - 1) + Fib(n - 2); }

    void Start()
    {
        var mono = Type.GetType("Mono.Runtime");
        runtime = mono != null ? "Mono " + mono.GetMethod("GetDisplayName", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.Invoke(null, null) : "not Mono";
        try
        {
            var b = new byte[512];
            forge_runtime_info(b, (UIntPtr)b.Length);
            info = System.Text.Encoding.UTF8.GetString(b).TrimEnd('\0');
        }
        catch (Exception e) { info = "forge_runtime_info: " + e.GetType().Name; }
        var sw = Stopwatch.StartNew();
        int f = Fib(30);
        bench = $"fib(30)={f} in {sw.ElapsedMilliseconds} ms";
        UnityEngine.Debug.Log($"[ForgeProbe] {runtime} | {info} | {bench} | Unity {Application.unityVersion}");
    }

    void Update()
    {
        if (cube) cube.Rotate(20f * Time.deltaTime, 45f * Time.deltaTime, 0f);
        frames++; acc += Time.unscaledDeltaTime;
        if (acc >= 0.5f) { fps = frames / acc; frames = 0; acc = 0; }
        bool tap = Input.GetMouseButtonDown(0);
        for (int i = 0; i < Input.touchCount; i++) if (Input.GetTouch(i).phase == TouchPhase.Began) tap = true;
        if (tap && ball)
        {
            var b = Instantiate(ball, new Vector3(UnityEngine.Random.Range(-2f, 2f), 6f, UnityEngine.Random.Range(-1f, 1f)), Quaternion.identity);
            b.SetActive(true);
            balls++;
        }
    }

    void OnGUI()
    {
        GUI.skin.label.fontSize = Mathf.Max(14, Screen.height / 32);
        GUILayout.BeginArea(new Rect(20, 20, Screen.width - 40, Screen.height - 40));
        GUILayout.Label("Forge launcher player - boot test");
        GUILayout.Label("runtime: " + runtime);
        GUILayout.Label(info);
        GUILayout.Label(bench);
        GUILayout.Label($"Unity {Application.unityVersion}  {SystemInfo.graphicsDeviceType}  {Screen.width}x{Screen.height}");
        GUILayout.Label($"{fps:F0} fps   balls {balls}   (tap to drop a ball)");
        GUILayout.EndArea();
    }
}
