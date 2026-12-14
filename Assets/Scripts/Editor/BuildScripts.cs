using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using System;
using System.IO;
using System.Linq;

public class BuildScripts
{
    private static readonly string[] NonGameplaySceneNames =
    {
        "Debug.unity",
        "LevelGenSandbox.unity",
    };

    [MenuItem("Build/Build WebGL Development")]
    public static void BuildWebGLDevelopment()
    {
        string[] args = Environment.GetCommandLineArgs();
        string buildPath = GetArgValue(args, "-customBuildPath") ?? "builds/webgl";
        bool noProfiler = args.Contains("-noProfiler") || Application.isBatchMode;
        bool wantScriptsOnly = args.Contains("-scriptsOnly");
        bool e2eScenesOnly = args.Contains("-e2eScenesOnly");

        BuildReport report = BuildWebGLDevelopment(buildPath, wantScriptsOnly, noProfiler, e2eScenesOnly);
        if (report.summary.result != BuildResult.Succeeded && Application.isBatchMode)
            EditorApplication.Exit(1);
    }

    public static BuildReport BuildWebGLDevelopment(string buildPath, bool scriptsOnly, bool noProfiler, bool e2eScenesOnly = false)
    {
        var enabledScenes = EditorBuildSettings.scenes
            .Where(s => s.enabled)
            .Select(s => s.path);
        if (e2eScenesOnly)
        {
            enabledScenes = enabledScenes.Where(p => !NonGameplaySceneNames.Any(ex => p.EndsWith("/" + ex, StringComparison.OrdinalIgnoreCase)));
        }
        string[] scenes = enabledScenes.ToArray();

        BuildOptions options = BuildOptions.Development;
        if (!noProfiler)
            options |= BuildOptions.ConnectWithProfiler;

        // Only pass BuildScriptsOnly when a previous data bundle exists so Unity won't fail on a clean directory.
        string buildSubDir = Path.Combine(buildPath, "Build");
        bool hasExistingData = Directory.Exists(buildSubDir)
            && Directory.EnumerateFiles(buildSubDir, "*.data*").Any();
        if (scriptsOnly && hasExistingData)
            options |= BuildOptions.BuildScriptsOnly;

        // Tune WebGL + IL2CPP for fast iteration:
        // - WasmCodeOptimization.BuildTimes avoids LTO/emcc link opt passes.
        // - Il2CppCodeGeneration.OptimizeSize enables Full Generic Sharing ("Faster (smaller) builds"),
        //   dramatically shrinking Il2CppGenericMethodPointerTable.c, Il2CppInvokerTable.cpp, and webgl.wasm (77MB -> 46MB).
        // Avoid overriding --compiler-flags=-O0 here: it bloats webgl.wasm back to ~75MB and invalidates
        // Bee's cached libil2cpp + GameAssembly .o files across builds.
        var previousCodeOpt = UnityEditor.WebGL.UserBuildSettings.codeOptimization;
        var previousCodeGen = PlayerSettings.GetIl2CppCodeGeneration(NamedBuildTarget.WebGL);

        UnityEditor.WebGL.UserBuildSettings.codeOptimization = UnityEditor.WebGL.WasmCodeOptimization.BuildTimes;
        if (previousCodeGen != Il2CppCodeGeneration.OptimizeSize)
            PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.WebGL, Il2CppCodeGeneration.OptimizeSize);

        try
        {
            Debug.Log($"[BuildScripts] Starting WebGL Development build -> {buildPath} (options: {options})");
            BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = buildPath,
                target = BuildTarget.WebGL,
                options = options
            });
            Debug.Log($"[BuildScripts] WebGL Development build {report.summary.result} in {report.summary.totalTime.TotalSeconds:F1}s (size: {report.summary.totalSize / (1024f * 1024f):F1} MB)");
            if (report.summary.result != BuildResult.Succeeded)
                Debug.LogError($"Build Failed: {report.summary.result}");
            return report;
        }
        finally
        {
            UnityEditor.WebGL.UserBuildSettings.codeOptimization = previousCodeOpt;
            if (previousCodeGen != Il2CppCodeGeneration.OptimizeSize)
                PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.WebGL, previousCodeGen);
        }
    }

    /// <summary>
    /// The release web build CI deploys (game-ci's <c>buildMethod</c>). Code optimization is an Editor user setting,
    /// kept in Library rather than ProjectSettings, so a CI Library would otherwise build with whatever it last had
    /// (this machine had "Shorter Build Time", the least optimized): set it here. game-ci passes the output folder as
    /// <c>-customBuildPath</c>.
    /// </summary>
    // Measured 2026-11-16 in Chrome, generating and planning 5 levels with WebAssembly 2023 on: Runtime Speed with LTO
    // took ~405 ms and Disk Size with LTO ~465 ms (Shorter Build Time without Wasm 2023: ~650 ms). Speed costs ~2.7 MB
    // more gzipped wasm (11.9 vs 9.2 MB), downloaded once and cached; a shooter's frame time matters more.
    private const UnityEditor.WebGL.WasmCodeOptimization ReleaseCodeOptimization = UnityEditor.WebGL.WasmCodeOptimization.RuntimeSpeedLTO;

    public static void BuildWebGLRelease()
    {
        string path = GetArgValue(Environment.GetCommandLineArgs(), "-customBuildPath") ?? "builds/webgl_release";
        var previous = UnityEditor.WebGL.UserBuildSettings.codeOptimization;
        var previousCodeGen = PlayerSettings.GetIl2CppCodeGeneration(NamedBuildTarget.WebGL);
        string previousIl2CppArgs = PlayerSettings.GetAdditionalIl2CppArgs();
        UnityEditor.WebGL.UserBuildSettings.codeOptimization = ReleaseCodeOptimization;
        PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.WebGL, Il2CppCodeGeneration.OptimizeSpeed);
        PlayerSettings.SetAdditionalIl2CppArgs(string.Empty);
        BuildResult result = BuildResult.Unknown;
        try
        {
            BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray(),
                locationPathName = path,
                target = BuildTarget.WebGL,
                options = BuildOptions.None,
            });
            result = report.summary.result;
            if (result != BuildResult.Succeeded)
                Debug.LogError($"Build Failed: {result}");
        }
        finally
        {
            UnityEditor.WebGL.UserBuildSettings.codeOptimization = previous;
            PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.WebGL, previousCodeGen);
            PlayerSettings.SetAdditionalIl2CppArgs(previousIl2CppArgs);
        }
        if (result != BuildResult.Succeeded && Application.isBatchMode)
            EditorApplication.Exit(1);
    }

    public static void BuildProject()
    {
        string[] args = Environment.GetCommandLineArgs();
        
        // Extract our custom arguments
        string platform = GetArgValue(args, "-buildPlatform");
        bool isDevelopment = args.Contains("-development");
        bool isProfiler = args.Contains("-profiler");

        BuildPlayerOptions buildPlayerOptions = new()
        {
            scenes = EditorBuildSettings.scenes
                .Where(s => s.enabled)
                .Select(s => s.path)
                .ToArray()
        };

        // Configure Platform Specifics
        switch (platform)
        {
            case "linux":
                buildPlayerOptions.target = BuildTarget.StandaloneLinux64;
                buildPlayerOptions.subtarget = (int)StandaloneBuildSubtarget.Server;
                buildPlayerOptions.locationPathName = "builds/linux_server/arena-server.x86_64";
                break;

            case "mac":
                buildPlayerOptions.target = BuildTarget.StandaloneOSX;
                buildPlayerOptions.subtarget = (int)StandaloneBuildSubtarget.Player;
                buildPlayerOptions.locationPathName = "builds/mac_client/Arena.app";
                break;

            case "windows":
                buildPlayerOptions.target = BuildTarget.StandaloneWindows64;
                buildPlayerOptions.subtarget = (int)StandaloneBuildSubtarget.Player;
                buildPlayerOptions.locationPathName = "builds/windows_client/Arena.exe";
                break;

            default:
                Debug.LogError($"Invalid platform: {platform}. Use linux, mac, or windows.");
                EditorApplication.Exit(1);
                return;
        }

        // Set Flags
        buildPlayerOptions.options = BuildOptions.None;
        if (isDevelopment)
        {
            buildPlayerOptions.options |= BuildOptions.Development | BuildOptions.AllowDebugging;
        }
        if (isProfiler)
        {
            buildPlayerOptions.options |= BuildOptions.ConnectWithProfiler;
        }

        Debug.Log($"Starting {platform} build at {buildPlayerOptions.locationPathName}...");
        BuildReport report = BuildPipeline.BuildPlayer(buildPlayerOptions);
        
        if (report.summary.result != BuildResult.Succeeded)
        {
            Debug.LogError($"Build Failed: {report.summary.result}");
            EditorApplication.Exit(1);
        }
    }

    // Helper to find the value following a specific flag
    private static string GetArgValue(string[] args, string flag)
    {
        int index = Array.IndexOf(args, flag);
        return (index >= 0 && index < args.Length - 1) ? args[index + 1] : null;
    }
}