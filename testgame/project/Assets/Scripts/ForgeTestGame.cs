using System;
using System.IO;
using UnityEngine;
using UnityEngine.UI;

// Runtime side of the converter test game: spins the objects, does file IO (System.Native on Unity 2021+),
// and shows a status line so a screenshot tells whether scripts, UI, text and IO work.
public class ForgeTestGame : MonoBehaviour
{
    public Text status;
    public Transform[] spin;
    float t0;
    string io = "?";

    void Start()
    {
        t0 = Time.realtimeSinceStartup;
        try
        {
            string dir = Path.Combine(Application.persistentDataPath, "forge-test");
            Directory.CreateDirectory(dir);
            string f = Path.Combine(dir, "save.txt");
            File.WriteAllText(f, DateTime.UtcNow.ToString("o"));
            io = File.Exists(f) && File.ReadAllText(f).Length > 0 ? "io ok" : "io read failed";
        }
        catch (Exception e) { io = "io failed: " + e.GetType().Name; }
        Debug.Log("[ForgeTest] started, Unity " + Application.unityVersion + ", " + io);
    }

    void Update()
    {
        foreach (var s in spin) if (s) s.Rotate(20 * Time.deltaTime, 45 * Time.deltaTime, 0, Space.Self);
        if (status)
            status.text = $"Forge test game - Unity {Application.unityVersion}\n{io} - {1f / Mathf.Max(Time.smoothDeltaTime, 1e-4f):0} fps - {Time.realtimeSinceStartup - t0:0}s";
    }
}
