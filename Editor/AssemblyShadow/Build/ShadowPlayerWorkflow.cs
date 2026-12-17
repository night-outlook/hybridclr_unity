using System;
using System.IO;
using System.Linq;
using HybridCLR.Editor.Commands;
using HybridCLR.Editor.Installer;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace HybridCLR.Editor.AssemblyShadow
{
    public static class ShadowPlayerWorkflow
    {
        [MenuItem("HybridCLR/Assembly Shadow/Build Development Baseline", false, 504)]
        public static void BuildBaseline() { Build(true); }

        [MenuItem("HybridCLR/Assembly Shadow/Build Development OFF Control", false, 505)]
        public static void BuildOffControl() { Build(false); }

        static void Build(bool enabled)
        {
            using (ShadowWorkflowInputs.Acquire()) BuildLocked(enabled);
        }

        static void BuildLocked(bool enabled)
        {
            var settings = AssemblyShadowSettings.Instance;
            AssemblyShadowSettingsUtil.ValidateSettingsOrThrow(settings);
            var target = EditorUserBuildSettings.activeBuildTarget;
            ShadowHash.Require(settings.enableAssemblyShadow && target == BuildTarget.StandaloneOSX &&
                settings.architecture == "arm64" && PlayerSettings.GetScriptingBackend(NamedBuildTarget.Standalone) == ScriptingImplementation.IL2CPP &&
                EditorUserBuildSettings.development && !EditorUserBuildSettings.buildScriptsOnly &&
                Path.GetFullPath(settings.sourcePinFile) == Path.GetFullPath("ProjectSettings/AssemblyShadowSourcePins.json"),
                "WorkflowTarget", "Requires configured arm64 macOS development IL2CPP project with pinned sources.");
#if UNITY_EDITOR_OSX
            ShadowHash.Require(UnityEditor.OSXStandalone.UserBuildSettings.architecture == OSArchitecture.ARM64 &&
                !UnityEditor.OSXStandalone.UserBuildSettings.createXcodeProject, "WorkflowArchitecture", "Expected an arm64 application.");
#else
            throw new PlatformNotSupportedException();
#endif
            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            ShadowHash.Require(scenes.Length > 0 && scenes.All(File.Exists), "WorkflowScenes", "Enable a bootstrap scene.");
            var pins = ShadowSourcePins.Read(settings.sourcePinFile, target, settings.architecture);
            var policy = AssemblyShadowSettingsUtil.CreatePolicyConfiguration(target);
            ShadowAssemblyPolicyValidator.ValidateBeforeCompile(policy, target).ThrowIfInvalid();
            var id = settings.buildId;
            var output = ShadowWorkflow.Output(Path.Combine(settings.baselineOutputRoot, target.ToString()), id);
            if (enabled) ShadowHash.Require(!Directory.Exists(output) && !File.Exists(output), "ArtifactExists", output);
            var root = ShadowWorkflow.Output(Path.Combine("HybridCLRData/AssemblyShadow/Players", enabled ? "ON" : "OFF"), id);
            ShadowHash.Require(!Directory.Exists(root) && !File.Exists(root), "ArtifactExists", root);
            var facade = ShadowWorkflowFacade.ReadCurrent(target);
            var installation = PinnedSourceInstaller.VerifyWorkflowInstallation();
            string original = PlayerSettings.GetAdditionalIl2CppArgs();
            var flag = "--compiler-flags=\"-DHYBRIDCLR_ENABLE_ASSEMBLY_SHADOW=" + (enabled ? "1" : "0") + "\"";
            ShadowHash.Require(string.IsNullOrEmpty(original) || original == flag ||
                original == "--compiler-flags=\"-DHYBRIDCLR_ENABLE_ASSEMBLY_SHADOW=" + (enabled ? "0" : "1") + "\"",
                "WorkflowCompilerFlags", "Cannot replace unrelated compiler options.");
            Directory.CreateDirectory(root);
            string snapshot = Path.GetFullPath(Path.Combine(root, "PlayerInputs"));
            string[] defines = ShadowReflectionBindingEvidence.CompilationDefines(new string[0]);
            string sourceHash = null;
            try
            {
                PlayerSettings.SetAdditionalIl2CppArgs(flag);
                PrebuildCommand.GenerateAll();
                string inventory = Path.Combine(root, "Inventory");
                ShadowGenerationOutput bridge = null;
                if (enabled)
                {
                    string compiler = AssemblySnapshot.CompileWithOptions(Path.Combine(root, "Compiler"), target,
                        settings.architecture, pins, policy, new string[0], true);
                    bridge = ShadowWorkflowGeneration.Generate(inventory, compiler, policy,
                        policy.assemblies.Where(a => a.isShadowCapable).Select(a => a.name).ToArray(),
                        SettingsUtil.GetAssembliesPostIl2CppStripDir(target), true);
                }
                using (enabled ? ShadowWorkflowGeneration.Install(inventory, bridge) : null)
                {
                    string generated = GenerationHash();
                    sourceHash = ShadowWorkflowInputs.Sources();
                    ShadowPlayerInputCapture.Begin(snapshot, id, target, settings.architecture, pins,
                        policy.assemblies.Where(a => a.isShadowCapable).Select(a => a.name).ToArray(), defines);
                    try
                    {
                        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
                            scenes = scenes, locationPathName = Path.Combine(root, id + ".app"),
                            target = target, targetGroup = BuildTargetGroup.Standalone,
                            options = BuildOptions.Development | BuildOptions.DetailedBuildReport | BuildOptions.CleanBuildCache,
                            extraScriptingDefines = defines
                        });
                        ShadowPlayerInputCapture.CompleteSuccessfulBuild(report);
                    }
                    finally { ShadowPlayerInputCapture.End(); }
                    ShadowHash.Require(generated == GenerationHash() && sourceHash == ShadowWorkflowInputs.Sources() && installation == PinnedSourceInstaller.VerifyWorkflowInstallation() &&
                        PlayerSettings.GetAdditionalIl2CppArgs() == flag, "WorkflowGenerationChanged", root);
                    File.WriteAllText(Path.Combine(root, "generation.sha256"), generated);
                    if (enabled) ShadowWorkflowGeneration.RequireLinked(bridge, AssemblySnapshot.ReadAndVerify(snapshot, true));
                }
            }
            finally { PlayerSettings.SetAdditionalIl2CppArgs(original); }

            if (!enabled) return;
            var session = ShadowBuildSession.Load();
            var resources = string.IsNullOrEmpty(settings.resourceBaselinePath) ? session.resourceBaselinePath : settings.resourceBaselinePath;
            ShadowBaselineManifestBuilder.BuildCore(new ShadowBaselineBuildRequest {
                playerInputSnapshot = snapshot, resourceBaselinePath = resources, outputDirectory = output,
                buildId = id, target = target, architecture = settings.architecture, sourcePins = pins, policy = policy,
                resources = JsonUtility.FromJson<ShadowResourceBuildMap>(File.ReadAllText(settings.resourceBuildMapPath))
            }, (directory, player) => {
                facade.Capture(directory, player);
                string inventory = Path.Combine(directory, "Inventory");
                GenerationIO.CopyTree(Path.Combine(root, "Inventory"), inventory);
                var installed = ShadowWorkflowGeneration.Read(inventory, target, settings.architecture);
                ShadowArtifactWriter.CopyVerified(player.nativeLibraryPath, directory, "Native/GameAssembly.dylib", player.nativeLibrarySha256);
                ShadowWorkflowGeneration.RequireLinked(installed, player, Path.Combine(directory, "Native/GameAssembly.dylib"));
                File.WriteAllText(Path.Combine(directory, "workflow-source.sha256"), sourceHash);
                string path = Path.Combine(directory, "baseline-manifest.json");
                var baseline = JsonUtility.FromJson<ShadowBaselineManifest>(File.ReadAllText(path));
                var identity = ShadowWorkflowIdentity.FromVerified(baseline, pins, player, installed, ShadowHash.File(path),
                    player.snapshotHash, ShadowHash.Text(player.nativeLibrarySha256 + sourceHash));
                ShadowArtifactWriter.Json(directory, "workflow-identity.json", identity);
            });
            session.playerInputSnapshot = snapshot;
            session.baselineManifestPath = Path.Combine(output, "baseline-manifest.json");
            session.baselineBuildId = id;
            session.Save();
        }

        internal static string GenerationHash()
        {
            var root = Path.Combine(SettingsUtil.LocalIl2CppDir, "libil2cpp", "hybridclr", "generated");
            return ShadowHash.Text(string.Join("\n", new[] { "AssemblyManifest.cpp", "MethodBridge.cpp", "UnityVersion.h" }
                .Select(name => name + "=" + ShadowHash.File(Path.Combine(root, name)))));
        }
    }
}
