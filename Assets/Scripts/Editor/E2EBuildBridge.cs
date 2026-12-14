using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

/// <summary>
/// File-based bridge under Temp/ so ArenaE2E can trigger WebGL Development builds and EditMode
/// unit tests directly inside an already-open Unity Editor without closing Unity or launching a
/// second batchmode instance. Uses a two-phase request file (refresh -> execute) so
/// AssetDatabase.Refresh() domain reloads resume cleanly.
/// </summary>
[InitializeOnLoad]
public static class E2EBuildBridge
{
    private const double PollIntervalSec = 0.25;

    private static readonly string TempDir = Path.GetFullPath("Temp");
    private static readonly string BridgeInfoPath = Path.Combine(TempDir, "e2e-build-bridge.json");
    private static readonly string RequestPath = Path.Combine(TempDir, "e2e-build-request.json");
    private static readonly string ResultPath = Path.Combine(TempDir, "e2e-build-result.json");

    private static double _nextPollTime;
    private static bool _busy;

    [Serializable]
    private class BridgeInfo
    {
        public int pid;
        public string unityVersion;
    }

    [Serializable]
    private class BridgeRequest
    {
        public string id = string.Empty;
        public string action = "build"; // "build" | "editModeTests"
        public string buildPath = string.Empty;
        public bool scriptsOnly = false;
        public bool noProfiler = true;
        public bool e2eScenesOnly = true;
        public string phase = string.Empty; // "refresh" -> "execute"
    }

    [Serializable]
    private class BridgeResultPayload
    {
        public string id;
        public bool ok;
        public float durationSec;
        public float totalSizeMb;
        public int passed;
        public int failed;
        public int skipped;
        public string[] failures;
        public string[] warnings;
        public string error;
    }

    static E2EBuildBridge()
    {
        if (Application.isBatchMode)
            return;

        WriteBridgeInfo();
        EditorApplication.quitting += CleanupBridgeInfo;
        EditorApplication.update += Poll;
    }

    private static void WriteBridgeInfo()
    {
        try
        {
            Directory.CreateDirectory(TempDir);
            var info = new BridgeInfo
            {
                pid = Process.GetCurrentProcess().Id,
                unityVersion = Application.unityVersion,
            };
            WriteFileAtomic(BridgeInfoPath, JsonUtility.ToJson(info));
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[E2EBuildBridge] Failed to publish bridge info: {ex.Message}");
        }
    }

    private static void CleanupBridgeInfo()
    {
        TryDelete(BridgeInfoPath);
        TryDelete(RequestPath);
    }

    private static void Poll()
    {
        if (_busy)
            return;

        double now = EditorApplication.timeSinceStartup;
        if (now < _nextPollTime)
            return;
        _nextPollTime = now + PollIntervalSec;

        if (!File.Exists(RequestPath))
            return;

        // Wait for any in-flight asset import or C# compilation to finish before acting.
        if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            return;

        BridgeRequest req;
        try
        {
            req = JsonUtility.FromJson<BridgeRequest>(File.ReadAllText(RequestPath));
        }
        catch
        {
            // Request file may still be in the middle of being written; retry on next tick.
            return;
        }

        if (req == null || string.IsNullOrEmpty(req.id))
            return;

        // Guard 1: Refuse while Unity Editor is in (or entering) Play Mode.
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        {
            TryDelete(RequestPath);
            string msg = "Unity Editor is currently in Play Mode. Exit Play Mode and re-run the tests.";
            Debug.LogWarning($"[E2EBuildBridge] {msg}");
            WriteResult(new BridgeResultPayload
            {
                id = req.id,
                ok = false,
                error = msg,
                warnings = Array.Empty<string>(),
                failures = Array.Empty<string>(),
            });
            return;
        }

        // Phase 1: Refresh AssetDatabase first so external C#/asset edits are imported and compiled.
        // Persist phase="execute" BEFORE Refresh() so if a C# domain reload fires, we resume right into Phase 2.
        if (string.IsNullOrEmpty(req.phase) || req.phase == "refresh")
        {
            req.phase = "execute";
            WriteFileAtomic(RequestPath, JsonUtility.ToJson(req));
            AssetDatabase.Refresh();
            return;
        }

        // Guard 2: Fail cleanly if the refresh/compile introduced C# compile errors.
        if (EditorUtility.scriptCompilationFailed)
        {
            TryDelete(RequestPath);
            string msg = "C# script compilation failed. Fix compile errors in the Unity Console and re-run.";
            Debug.LogError($"[E2EBuildBridge] {msg}");
            WriteResult(new BridgeResultPayload
            {
                id = req.id,
                ok = false,
                error = msg,
                warnings = Array.Empty<string>(),
                failures = Array.Empty<string>(),
            });
            return;
        }

        string action = string.IsNullOrEmpty(req.action) ? "build" : req.action;
        if (action == "editModeTests")
        {
            RunEditModeTests(req);
            return;
        }

        RunWebGLBuild(req);
    }

    private static void RunWebGLBuild(BridgeRequest req)
    {
        // Guard 3: Warn about any open scenes with unsaved edits (BuildPlayer uses last saved scene state on disk).
        var dirtyScenes = GetDirtySceneNames();
        var warnings = new List<string>();
        if (dirtyScenes.Count > 0)
        {
            string warn = $"Unsaved scene changes in Unity Editor ({string.Join(", ", dirtyScenes)}) — " +
                          "the build will use the last saved scene files on disk.";
            warnings.Add(warn);
            Debug.LogWarning($"[E2EBuildBridge] {warn}");
        }

        // Consume request before building so a crash or exception cannot re-trigger an infinite loop.
        TryDelete(RequestPath);
        _busy = true;
        try
        {
            string targetPath = string.IsNullOrWhiteSpace(req.buildPath) ? "builds/webgl" : req.buildPath;
            BuildReport report = BuildScripts.BuildWebGLDevelopment(
                targetPath,
                req.scriptsOnly,
                req.noProfiler,
                req.e2eScenesOnly
            );
            bool ok = report.summary.result == BuildResult.Succeeded;
            WriteResult(new BridgeResultPayload
            {
                id = req.id,
                ok = ok,
                durationSec = (float)report.summary.totalTime.TotalSeconds,
                totalSizeMb = report.summary.totalSize / (1024f * 1024f),
                warnings = warnings.ToArray(),
                failures = Array.Empty<string>(),
                error = ok ? null : $"Unity BuildPlayer finished with result: {report.summary.result}",
            });
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            WriteResult(new BridgeResultPayload
            {
                id = req.id,
                ok = false,
                warnings = warnings.ToArray(),
                failures = Array.Empty<string>(),
                error = ex.Message,
            });
        }
        finally
        {
            _busy = false;
        }
    }

    private static void RunEditModeTests(BridgeRequest req)
    {
        // TestRunnerApi pops up a modal "Save modified scenes?" dialog if scenes are dirty, which blocks CLI runs.
        var dirtyScenes = GetDirtySceneNames();
        if (dirtyScenes.Count > 0)
        {
            TryDelete(RequestPath);
            string msg = $"Unsaved scenes in Unity Editor ({string.Join(", ", dirtyScenes)}). Save scenes before running EditMode tests.";
            Debug.LogWarning($"[E2EBuildBridge] {msg}");
            WriteResult(new BridgeResultPayload
            {
                id = req.id,
                ok = false,
                error = msg,
                warnings = Array.Empty<string>(),
                failures = Array.Empty<string>(),
            });
            return;
        }

        TryDelete(RequestPath);
        _busy = true;
        TestRunnerApi api = null;
        EditModeCollector collector = null;
        try
        {
            api = ScriptableObject.CreateInstance<TestRunnerApi>();
            api.hideFlags = HideFlags.HideAndDontSave;
            collector = new EditModeCollector(req.id, api);
            api.RegisterCallbacks(collector);
            Debug.Log("[E2EBuildBridge] EditMode test run started (synchronous).");
            api.Execute(new ExecutionSettings(new Filter { testMode = TestMode.EditMode })
            {
                runSynchronously = true,
            });
            if (!collector.Finished)
            {
                // Synchronous run completed without invoking RunFinished (e.g. 0 tests or cancelled).
                collector.ForceFinish("EditMode test runner did not invoke RunFinished.");
            }
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
            if (collector == null || !collector.Finished)
            {
                WriteResult(new BridgeResultPayload
                {
                    id = req.id,
                    ok = false,
                    warnings = Array.Empty<string>(),
                    failures = Array.Empty<string>(),
                    error = ex.Message,
                });
            }
        }
        finally
        {
            if (api != null)
            {
                if (collector != null)
                    try { api.UnregisterCallbacks(collector); } catch { }
                try { UnityEngine.Object.DestroyImmediate(api); } catch { }
            }
            _busy = false;
        }
    }

    private sealed class EditModeCollector : ICallbacks
    {
        private readonly string _requestId;
        private readonly TestRunnerApi _api;
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private readonly List<string> _failures = new();
        private int _passed;
        private int _failed;
        private int _skipped;

        public bool Finished { get; private set; }

        public EditModeCollector(string requestId, TestRunnerApi api)
        {
            _requestId = requestId;
            _api = api;
        }

        public void RunStarted(ITestAdaptor _) { }
        public void TestStarted(ITestAdaptor _) { }

        public void TestFinished(ITestResultAdaptor result)
        {
            if (result.HasChildren)
                return;

            switch (result.TestStatus)
            {
                case TestStatus.Passed:
                    _passed++;
                    break;
                case TestStatus.Failed:
                case TestStatus.Inconclusive:
                    _failed++;
                    string msg = (result.Message ?? string.Empty).Replace("\r", "").Replace("\n", " ").Trim();
                    _failures.Add($"{result.FullName}: {msg}");
                    break;
                case TestStatus.Skipped:
                    _skipped++;
                    break;
            }
        }

        public void RunFinished(ITestResultAdaptor _)
        {
            if (Finished) return;
            Finished = true;
            _sw.Stop();

            bool ok = _failed == 0;
            Debug.Log($"[E2EBuildBridge] EditMode tests finished in {_sw.Elapsed.TotalSeconds:F1}s (passed={_passed}, failed={_failed}, skipped={_skipped}).");
            WriteResult(new BridgeResultPayload
            {
                id = _requestId,
                ok = ok,
                durationSec = (float)_sw.Elapsed.TotalSeconds,
                passed = _passed,
                failed = _failed,
                skipped = _skipped,
                failures = _failures.ToArray(),
                warnings = Array.Empty<string>(),
                error = ok ? null : $"{_failed} EditMode test(s) failed.",
            });
        }

        public void ForceFinish(string errorMessage)
        {
            if (Finished) return;
            Finished = true;
            _sw.Stop();
            WriteResult(new BridgeResultPayload
            {
                id = _requestId,
                ok = false,
                durationSec = (float)_sw.Elapsed.TotalSeconds,
                passed = _passed,
                failed = _failed,
                skipped = _skipped,
                failures = _failures.ToArray(),
                warnings = Array.Empty<string>(),
                error = errorMessage,
            });
        }
    }

    private static List<string> GetDirtySceneNames()
    {
        var dirtyNames = new List<string>();
        int count = SceneManager.sceneCount;
        for (int i = 0; i < count; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            if (scene.IsValid() && scene.isDirty)
            {
                dirtyNames.Add(string.IsNullOrEmpty(scene.name) ? "<Untitled>" : scene.name);
            }
        }
        return dirtyNames;
    }

    private static void WriteResult(BridgeResultPayload payload)
    {
        WriteFileAtomic(ResultPath, JsonUtility.ToJson(payload));
    }

    private static void WriteFileAtomic(string path, string contents)
    {
        string tmp = $"{path}.{Process.GetCurrentProcess().Id}.tmp";
        File.WriteAllText(tmp, contents);
        if (File.Exists(path))
            File.Delete(path);
        File.Move(tmp, path);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }
}
