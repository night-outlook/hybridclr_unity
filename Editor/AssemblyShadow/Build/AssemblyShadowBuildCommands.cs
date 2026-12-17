using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace HybridCLR.Editor.AssemblyShadow
{
    public static class AssemblyShadowBuildCommands
    {
        [MenuItem("HybridCLR/Assembly Shadow/Build Baseline Manifest", false, 500)]
        public static void BuildBaselineManifest()
        {
            var settings = RequireSettings();
            var session = ShadowBuildSession.Load();
            BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
            ShadowHash.Require(File.Exists(settings.resourceBuildMapPath), "ResourceMapMissing", settings.resourceBuildMapPath);
            string snapshot = Argument("-shadowPlayerSnapshot", string.IsNullOrEmpty(settings.playerInputSnapshot) ? session.playerInputSnapshot : settings.playerInputSnapshot);
            string buildId = AssemblySnapshot.ReadAndVerify(snapshot, true).buildId;
            string destination = Path.Combine(settings.baselineOutputRoot, target.ToString(), buildId);
            var result = ShadowBaselineManifestBuilder.Build(new ShadowBaselineBuildRequest
            {
                playerInputSnapshot = snapshot, outputDirectory = destination, buildId = buildId,
                resourceBaselinePath = string.IsNullOrEmpty(settings.resourceBaselinePath) ? session.resourceBaselinePath : settings.resourceBaselinePath,
                target = target, architecture = settings.architecture, sourcePins = ShadowSourcePins.Read(settings.sourcePinFile, target, settings.architecture),
                policy = AssemblyShadowSettingsUtil.CreatePolicyConfiguration(target),
                resources = JsonUtility.FromJson<ShadowResourceBuildMap>(File.ReadAllText(settings.resourceBuildMapPath)),
            });
            session.baselineManifestPath = Path.Combine(destination, "baseline-manifest.json");
            session.baselineBuildId = buildId;
            session.Save();
            Debug.Log("[AssemblyShadow] Baseline manifest: " + session.baselineManifestPath + ", Player input snapshot " + result.playerInputSnapshotHash);
        }

        [MenuItem("HybridCLR/Assembly Shadow/Compile Patch Snapshot", false, 501)]
        public static void CompilePatchSnapshot()
        {
            var settings = RequireSettings();
            BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
            string define = Argument("-shadowDefine", "");
            var session = ShadowBuildSession.Load();
            session.currentCompileSnapshot = AssemblySnapshot.Compile(Path.Combine("HybridCLRData/AssemblyShadow/CompileSnapshots", Guid.NewGuid().ToString("N")),
                target, settings.architecture, ShadowSourcePins.Read(settings.sourcePinFile, target, settings.architecture),
                AssemblyShadowSettingsUtil.CreatePolicyConfiguration(target), string.IsNullOrWhiteSpace(define) ? new string[0] : new[] { define });
            session.Save();
            Debug.Log("[AssemblyShadow] Captured single compile output: " + session.currentCompileSnapshot);
        }

        [MenuItem("HybridCLR/Assembly Shadow/Build Baseline Resources", false, 499)]
        public static void BuildBaselineResources()
        {
            var settings = RequireSettings();
            BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
            var session = ShadowBuildSession.Load();
            session.resourceBaselinePath = ShadowResourceBaseline.Build(new ShadowResourceBuildRequest
            {
                outputDirectory = Path.Combine("HybridCLRData/AssemblyShadow/ResourceBaselines", target.ToString(), Guid.NewGuid().ToString("N")),
                target = target, architecture = settings.architecture,
                sourcePins = ShadowSourcePins.Read(settings.sourcePinFile, target, settings.architecture),
                policy = AssemblyShadowSettingsUtil.CreatePolicyConfiguration(target),
                captureCompilerMode = true, developmentBuild = EditorUserBuildSettings.development,
                resources = JsonUtility.FromJson<ShadowResourceBuildMap>(File.ReadAllText(settings.resourceBuildMapPath)),
            });
            session.Save();
            Debug.Log("[AssemblyShadow] Built and froze resource ABI/index/bundle evidence: " + session.resourceBaselinePath);
        }

        [MenuItem("HybridCLR/Assembly Shadow/Build Patch", false, 502)]
        public static void BuildPatch()
        {
            var settings = RequireSettings();
            var session = ShadowBuildSession.Load();
            BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
            string patchId = Argument("-shadowPatchId", settings.patchId);
            string output = ShadowWorkflow.Output(Path.Combine(settings.patchOutputRoot, target.ToString()), patchId);
            var result = ShadowPatchManifestBuilder.Build(new ShadowPatchBuildRequest
            {
                baselineManifestPath = string.IsNullOrEmpty(settings.baselineManifestPath) ? session.baselineManifestPath : settings.baselineManifestPath,
                currentCompileSnapshot = string.IsNullOrEmpty(settings.currentCompileOutput) ? session.currentCompileSnapshot : settings.currentCompileOutput,
                outputDirectory = output, patchId = patchId, target = target, architecture = settings.architecture,
                sourcePins = ShadowSourcePins.Read(settings.sourcePinFile, target, settings.architecture), policy = AssemblyShadowSettingsUtil.CreatePolicyConfiguration(target),
                dllOnly = Argument("-shadowAllowResourceRebuild", "false") != "true", includePdb = settings.includePdbInDevelopmentPatch,
            });
            Debug.Log("[AssemblyShadow] Unsigned patch: " + output + ", closure=" + string.Join(", ", result.loadOrder));
        }

        [MenuItem("HybridCLR/Assembly Shadow/Compile and Analyze", false, 503)]
        public static void CompileAndAnalyze()
        {
            var settings = RequireSettings();
            var target = EditorUserBuildSettings.activeBuildTarget;
            string define = WorkflowArgument("-shadowDefine", "");
            string baseline = string.IsNullOrEmpty(settings.baselineManifestPath)
                ? ShadowBuildSession.Load().baselineManifestPath : settings.baselineManifestPath;
            string result = ShadowWorkflow.CompileAndAnalyze(Path.Combine(settings.patchOutputRoot, target.ToString()),
                WorkflowArgument("-shadowPatchId", settings.patchId), WorkflowArgument("-shadowBaselineManifest", baseline),
                settings.sourcePinFile, target, settings.architecture, AssemblyShadowSettingsUtil.CreatePolicyConfiguration(target),
                string.IsNullOrWhiteSpace(define) ? new string[0] : new[] { define },
                !WorkflowBoolean("-shadowAllowResourceRebuild", false), settings.includePdbInDevelopmentPatch,
                WorkflowBoolean("-shadowDevelopment", EditorUserBuildSettings.development),
                replaceAllBundles: WorkflowBoolean("-shadowReplaceAllBundles", false));
            Debug.Log("[AssemblyShadow] Analysis only (NotDeployable): " + result);
        }

        private static bool WorkflowBoolean(string name, bool fallback)
        {
            var value = WorkflowArgument(name, fallback ? "true" : "false");
            ShadowHash.Require(value == "true" || value == "false", "WorkflowBoolean", name);
            return value == "true";
        }

        internal static string WorkflowArgument(string name, string fallback)
        {
            var args = Environment.GetCommandLineArgs();
            var index = Array.IndexOf(args, name);
            if (index < 0) return fallback;
            ShadowHash.Require(Array.LastIndexOf(args, name) == index && index + 1 < args.Length &&
                !string.IsNullOrWhiteSpace(args[index + 1]) && !args[index + 1].StartsWith("-", StringComparison.Ordinal),
                "WorkflowArgument", name);
            return args[index + 1];
        }

        private static AssemblyShadowSettings RequireSettings()
        {
            var settings = AssemblyShadowSettings.Instance;
            ShadowHash.Require(settings.enableAssemblyShadow, "FeatureDisabled", "Enable the independent Assembly Shadow settings first.");
            AssemblyShadowSettingsUtil.ValidateSettingsOrThrow(settings);
            return settings;
        }

        public static string Argument(string name, string fallback)
        {
            var args = Environment.GetCommandLineArgs();
            int index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
        }
    }
}
