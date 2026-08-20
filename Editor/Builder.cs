using System.Collections.Generic;
using System.IO;
using UnityEditor;
#if !DISABLE_ADDRESSABLES
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Build;
using UnityEditor.AddressableAssets.Settings;
#endif
using UnityEditor.Build.Pipeline.Utilities;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace MultiplayerARPG
{
    public static class Builder
    {
        public static void Build(BuildTarget target, StandaloneBuildSubtarget subTarget, string defaultOutputPath = null, bool? defaultCleanContent = null, string defaultExeName = null, bool buildAddressables = true)
        {
            string outputPath = string.IsNullOrEmpty(defaultOutputPath) ? $"./Builds/{target}" : defaultOutputPath;
            string exeName = string.IsNullOrEmpty(defaultExeName) ? "Build.exe" : defaultExeName;
            string bundleVersion = PlayerSettings.bundleVersion;
            string addressableProfileName = "Default";
            bool developmentMode = false;
            bool enableDeepProfilingSupport = false;

            string versionCode = "";
            string keystoreName = PlayerSettings.Android.keystoreName;
            string keystorePass = PlayerSettings.Android.keystorePass;
            string keyaliasName = PlayerSettings.Android.keyaliasName;
            string keyaliasPass = PlayerSettings.Android.keyaliasPass;
            bool buildAppBundle = EditorUserBuildSettings.buildAppBundle;

            bool cleanContent = defaultCleanContent ?? target == BuildTarget.WebGL;
            bool purgeCache = false;
            bool generateMapServerDockerfile = false;
            int mapServerPortInDockerfile = 6000;

            switch (target)
            {
                case BuildTarget.Android:
                    versionCode = PlayerSettings.Android.bundleVersionCode.ToString();
                    break;
                case BuildTarget.iOS:
                    versionCode = PlayerSettings.iOS.buildNumber;
                    break;
            }

            string[] args = System.Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; ++i)
            {
                if (args[i].ToLower().Equals("-outputpath") && i + 1 < args.Length)
                    outputPath = args[i + 1];
                if (args[i].ToLower().Equals("-exename") && i + 1 < args.Length)
                    exeName = args[i + 1];
                if (args[i].ToLower().Equals("-bundleversion") && i + 1 < args.Length)
                    bundleVersion = args[i + 1];
                if (args[i].ToLower().Equals("-versioncode") && i + 1 < args.Length)
                    versionCode = args[i + 1];
                if (args[i].ToLower().Equals("-keystorename") && i + 1 < args.Length)
                    keystoreName = args[i + 1];
                if (args[i].ToLower().Equals("-keystorepass") && i + 1 < args.Length)
                    keystorePass = args[i + 1];
                if (args[i].ToLower().Equals("-keyaliasname") && i + 1 < args.Length)
                    keyaliasName = args[i + 1];
                if (args[i].ToLower().Equals("-keyaliaspass") && i + 1 < args.Length)
                    keyaliasPass = args[i + 1];
                if (args[i].ToLower().Equals("-addressableprofilename") && i + 1 < args.Length)
                    addressableProfileName = args[i + 1];
                if (args[i].ToLower().Equals("-buildappbundle") && i + 1 < args.Length)
                    buildAppBundle = bool.Parse(args[i + 1]);
                if (args[i].ToLower().Equals("-developmentmode") && i + 1 < args.Length)
                    developmentMode = bool.Parse(args[i + 1]);
                if (args[i].ToLower().Equals("-cleancontent") && i + 1 < args.Length)
                    cleanContent = bool.Parse(args[i + 1]);
                if (args[i].ToLower().Equals("-purgecache") && i + 1 < args.Length)
                    purgeCache = bool.Parse(args[i + 1]);
                if (args[i].ToLower().Equals("-generatemapserverdockerfile") && i + 1 < args.Length)
                    generateMapServerDockerfile = bool.Parse(args[i + 1]);
                if (args[i].ToLower().Equals("-mapserverportindockerfile") && i + 1 < args.Length)
                    mapServerPortInDockerfile = int.Parse(args[i + 1]);
                if (args[i].ToLower().Equals("-enabledeepprofilingsupport") && i + 1 < args.Length)
                    enableDeepProfilingSupport = bool.Parse(args[i + 1]);
            }

            if (string.IsNullOrEmpty(outputPath))
            {
                Debug.LogError("No output path");
                return;
            }

            if (EditorUserBuildSettings.activeBuildTarget != target)
            {
                BuildTargetGroup targetGroup = BuildPipeline.GetBuildTargetGroup(target);
                Debug.Log($"Switching active build target from {EditorUserBuildSettings.activeBuildTarget} to {target} before build.");
                if (!EditorUserBuildSettings.SwitchActiveBuildTarget(targetGroup, target))
                {
                    Debug.LogError($"Failed to switch active build target to {target}.");
                    if (Application.isBatchMode)
                        EditorApplication.Exit(1);
                    return;
                }
            }

            switch (target)
            {
                case BuildTarget.Android:
                    PlayerSettings.Android.bundleVersionCode = int.Parse(versionCode);
                    PlayerSettings.Android.keystoreName = keystoreName;
                    PlayerSettings.Android.keystorePass = keystorePass;
                    PlayerSettings.Android.keyaliasName = keyaliasName;
                    PlayerSettings.Android.keyaliasPass = keyaliasPass;
                    EditorUserBuildSettings.buildAppBundle = buildAppBundle;
                    break;
                case BuildTarget.iOS:
                    PlayerSettings.iOS.buildNumber = versionCode;
                    break;
            }

            PlayerSettings.bundleVersion = bundleVersion;

            List<string> scenes = new List<string>();
            for (int i = 0; i < EditorBuildSettings.scenes.Length; ++i)
            {
                if (EditorBuildSettings.scenes[i].enabled)
                {
                    scenes.Add(EditorBuildSettings.scenes[i].path);
                    Debug.Log($"Add {EditorBuildSettings.scenes[i].path} to scenes in build list.");
                }
            }

#if UNITY_2021_1_OR_NEWER
            string locationPathName = target == BuildTarget.WebGL
                ? outputPath
                : Path.Combine(outputPath, exeName);

            BuildPlayerOptions options = new BuildPlayerOptions
            {
                target = target,
                options = developmentMode ? BuildOptions.Development : BuildOptions.None,
                subtarget = (int)subTarget,
                locationPathName = locationPathName,
                scenes = scenes.ToArray(),
            };

            if (enableDeepProfilingSupport && developmentMode)
                options.options |= BuildOptions.EnableDeepProfilingSupport;

            if (target == BuildTarget.WebGL && cleanContent)
                options.options |= BuildOptions.CleanBuildCache;
#else
            BuildPlayerOptions options = new BuildPlayerOptions
            {
                target = target,
                options = BuildOptions.None,
                locationPathName = target == BuildTarget.WebGL ? outputPath : Path.Combine(outputPath, exeName),
                scenes = scenes.ToArray(),
            };
#endif
            AssetEditorMenu.ValidateGameDataAndPrefabs();
#if !DISABLE_ADDRESSABLES
            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            string profileId = settings.profileSettings.GetProfileId(addressableProfileName);
            settings.activeProfileId = profileId;
            AddressableAssetSettings.PlayerBuildOption preChangeBuildOption = settings.BuildAddressablesWithPlayerBuild;
            settings.BuildAddressablesWithPlayerBuild = buildAddressables
                ? AddressableAssetSettings.PlayerBuildOption.BuildWithPlayer
                : AddressableAssetSettings.PlayerBuildOption.DoNotBuildWithPlayer;
            if (cleanContent)
            {
                if (target == BuildTarget.WebGL && Directory.Exists(outputPath))
                    Directory.Delete(outputPath, true);
                CleanAddressablePlayerContent();
            }
            if (purgeCache)
                PurgeBuildCache();
            BuildReport report;
            try
            {
                report = BuildPipeline.BuildPlayer(options);
            }
            finally
            {
                settings.BuildAddressablesWithPlayerBuild = preChangeBuildOption;
            }
            if (generateMapServerDockerfile)
                GenerateMapServerDockerfile(outputPath, exeName, mapServerPortInDockerfile);
            Debug.Log($"Build {target}, {subTarget}, v.{bundleVersion}({versionCode}), aa profile: {addressableProfileName}\nResult: {report.summary.result}");
            if (report.summary.result != BuildResult.Succeeded)
            {
                if (Application.isBatchMode)
                    EditorApplication.Exit(1);
                return;
            }
#endif
            if (Application.isBatchMode)
                EditorApplication.Exit(0);
        }

        public static void BuildWindows64Server()
        {
            Build(BuildTarget.StandaloneWindows64, StandaloneBuildSubtarget.Server);
        }

        public static void BuildLinux64Server()
        {
            Build(BuildTarget.StandaloneLinux64, StandaloneBuildSubtarget.Server);
        }

        [MenuItem("Tools/Build macOS Server", priority = 1999)]
        public static void BuildMacOSServerFromMenu()
        {
            string projectPath = Directory.GetParent(Application.dataPath).FullName;
            string outputPath = Path.Combine(projectPath, "Builds", "server");
            Build(BuildTarget.StandaloneOSX, StandaloneBuildSubtarget.Player, outputPath, false, "server.app");
        }

        [MenuItem("Tools/Build macOS Server Content", priority = 2000)]
        public static void BuildMacOSServerContentFromMenu()
        {
#if DISABLE_ADDRESSABLES
            Debug.LogError("Addressables are disabled for this build.");
#else
            BuildTarget target = BuildTarget.StandaloneOSX;
            if (EditorUserBuildSettings.activeBuildTarget != target)
            {
                BuildTargetGroup targetGroup = BuildPipeline.GetBuildTargetGroup(target);
                if (!EditorUserBuildSettings.SwitchActiveBuildTarget(targetGroup, target))
                {
                    Debug.LogError($"Failed to switch active build target to {target}.");
                    return;
                }
            }

            AssetEditorMenu.ValidateGameDataAndPrefabs();
            AddressableAssetSettings settings = AddressableAssetSettingsDefaultObject.Settings;
            string profileId = settings.profileSettings.GetProfileId("Default");
            if (!string.IsNullOrEmpty(profileId))
                settings.activeProfileId = profileId;

            AddressableAssetSettings.BuildPlayerContent(out AddressablesPlayerBuildResult result);
            if (!string.IsNullOrEmpty(result.Error))
            {
                Debug.LogError($"Failed to build macOS server Addressables: {result.Error}");
                return;
            }

            string sourcePath = Path.GetDirectoryName(result.OutputPath);
            string projectPath = Directory.GetParent(Application.dataPath).FullName;
            string destinationPath = Path.Combine(projectPath, "Builds", "server", "server.app", "Contents", "Resources", "Data", "StreamingAssets", "aa");
            if (string.IsNullOrEmpty(sourcePath) || !Directory.Exists(sourcePath))
            {
                Debug.LogError($"Addressables output was not found: {sourcePath}");
                return;
            }

            if (Directory.Exists(destinationPath))
                Directory.Delete(destinationPath, true);
            FileUtil.CopyFileOrDirectory(sourcePath, destinationPath);
            Debug.Log($"Built macOS server Addressables and copied them to {destinationPath}");
#endif
        }

        public static void BuildAndroid()
        {
            Build(BuildTarget.Android, StandaloneBuildSubtarget.Player);
        }

        public static void BuildiOS()
        {
            Build(BuildTarget.iOS, StandaloneBuildSubtarget.Player);
        }

        public static void BuildWebGL()
        {
            Build(BuildTarget.WebGL, StandaloneBuildSubtarget.Player);
        }

        [MenuItem("Tools/Build WebGL", priority = 2000)]
        public static void BuildWebGLFromMenu()
        {
            BuildWebGLFromMenu(true);
        }

        [MenuItem("Tools/Build WebGL Fast (No Clean)", priority = 2001)]
        public static void BuildWebGLFastFromMenu()
        {
            BuildWebGLFromMenu(false);
        }

        private static void BuildWebGLFromMenu(bool cleanContent)
        {
            string projectPath = Directory.GetParent(Application.dataPath).FullName;
            string outputPath = Path.Combine(projectPath, "Builds", "WebGL");
            Build(BuildTarget.WebGL, StandaloneBuildSubtarget.Player, outputPath, cleanContent);
        }

        public static void CleanAddressablePlayerContent()
        {
#if !DISABLE_ADDRESSABLES
            AddressableAssetSettings.CleanPlayerContent();
            Debug.Log("Cleaned previous Addressables build output.");
#endif
        }

        public static void PurgeBuildCache()
        {
            BuildCache.PurgeCache(false);
            Debug.Log("Purged global SBP build cache.");
        }
        public static void GenerateMapServerDockerfile(string buildPath, string exeName, int port = 6000)
        {
            string shFilePath = Path.Combine(buildPath, "run.sh");
            string shFileContent = $@"#!/bin/bash

# Command to run your Unity server executable
EXECUTABLE=""./{exeName}""
ARGS=""-batchmode -nographics -logfile /dev/stdout -startMapServer""

while true; do
    echo ""Starting server...""
    $EXECUTABLE $ARGS
    EXIT_CODE=$?
    echo ""Server exited with code $EXIT_CODE. Restarting in 2 seconds...""
    sleep 2
done
";
            File.WriteAllText(
                shFilePath,
                shFileContent.Replace("\r\n", "\n"), // force LF
                new System.Text.UTF8Encoding(false) // no BOM
            );
            Debug.Log($"Sh generated at: {shFilePath}");

            string dockerFilePath = Path.Combine(buildPath, "Dockerfile");
            string dockerFileContent = $@"# Use a lightweight base image with the necessary dependencies
FROM ubuntu:22.04

# Set environment variables
ENV DEBIAN_FRONTEND=noninteractive

# Install necessary packages
RUN apt-get update && apt-get install -y \
    libglib2.0-0 \
    libsm6 \
    libxi6 \
    libxcursor1 \
    libxrandr2 \
    libxinerama1 \
    libglu1-mesa \
    libnss3 \
    libgcc1 \
    libgconf-2-4 \
    libnss3 \
    libxss1 \
    libc6-dev \
    && rm -rf /var/lib/apt/lists/*

# Set the working directory
WORKDIR /unity-server

# Copy the Unity build to the container
COPY . /unity-server

# Ensure the server binary has execution permissions
RUN chmod +x /unity-server/{exeName}
RUN chmod +x /unity-server/run.sh

# Convert CRLF -> LF just in case
RUN sed -i 's/\r$//' /unity-server/run.sh

# Expose any ports the server needs to communicate on
EXPOSE {port}/tcp {port}/udp

# `mapPort` map-server port
ENV mapPort={port}

# Define the command to run the server
ENTRYPOINT [""./run.sh""]";

            File.WriteAllText(dockerFilePath, dockerFileContent);
            Debug.Log($"Dockerfile generated at: {dockerFilePath}");
        }
    }
}
