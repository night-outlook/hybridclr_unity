using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace HybridCLR.Editor.AssemblyShadow
{
    public static class ShadowWorkflow
    {
        public static string Output(string root, string id)
        {
            ShadowHash.Require(Regex.IsMatch(id ?? "", @"\A[A-Za-z0-9_-][A-Za-z0-9_.-]{0,119}\z") &&
                !id.EndsWith(".", StringComparison.Ordinal) &&
                !Regex.IsMatch(id, @"(?i)^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)"), "WorkflowId", id);
            string path = ShadowHash.SafeChild(root, id);
            RejectLinks(path);
            return path;
        }

        internal static void RejectLinks(string path)
        {
            for (var current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            {
                try
                {
                    ShadowHash.Require((File.GetAttributes(current) & FileAttributes.ReparsePoint) == 0, "WorkflowLink", current);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }

        [Serializable]
        internal sealed class Analysis
        {
            public int schemaVersion = 1;
            public string disposition = "NotDeployable";
            public bool development, dllOnly, replaceAllBundles, includeAnalysisPdb;
            public string resourceTreeSha256;
            public string baselineSha256, snapshotHash, patchSha256, compilerModeSha256, workflowIdentitySha256, inputTreeSha256;
            public string demandOutputHash, genericDemandHash;
        }

        internal static string ResourceTree(string root, bool dllOnly, bool replaceAll)
        {
            ShadowHash.Require(!dllOnly || !replaceAll, "WorkflowResourceMode", root);
            if (dllOnly) return ShadowHash.Text("DLL-only");
            string tree = ShadowWorkflowInputs.Tree(Path.Combine(root, "ResourceTarget"));
            return replaceAll ? ShadowHash.Text("FullCatalog/1/" + tree) : tree;
        }

        // A fresh working directory prevents reuse of session-selected compile output.
        // This operation never writes a deployment receipt.
        public static string CompileAndAnalyze(string destinationRoot, string patchId, string baselinePath,
            string pinsPath, BuildTarget target, string architecture, ShadowPolicyConfiguration policy,
            string[] defines, bool dllOnly, bool includePdb, bool development, ShadowResourceBuildMap resourceMap = null,
            bool replaceAllBundles = false)
        {
            using (ShadowWorkflowInputs.Acquire())
                return AnalyzeLocked(destinationRoot, patchId, baselinePath, pinsPath, target, architecture, policy,
                    defines, dllOnly, includePdb, development, resourceMap, replaceAllBundles);
        }

        static string AnalyzeLocked(string destinationRoot, string patchId, string baselinePath,
            string pinsPath, BuildTarget target, string architecture, ShadowPolicyConfiguration policy,
            string[] defines, bool dllOnly, bool includePdb, bool development, ShadowResourceBuildMap resourceMap = null,
            bool replaceAllBundles = false)
        {
            ShadowHash.Require(!dllOnly || (resourceMap == null && !replaceAllBundles), "WorkflowResourceMode", patchId);
            string destination = Output(destinationRoot, patchId);
            string baselineRoot = Path.GetDirectoryName(Path.GetFullPath(baselinePath));
            var inputs = ShadowWorkflowInputs.Sources();
            var baselineTree = ShadowWorkflowInputs.Tree(baselineRoot);
            RejectLinks(baselinePath);
            RejectLinks(pinsPath);
            ShadowHash.Require(Path.GetFullPath(pinsPath) == Path.GetFullPath("ProjectSettings/AssemblyShadowSourcePins.json"),
                "WorkflowPins", pinsPath);
            string baselineHash = ShadowHash.File(baselinePath);
            string pinsHash = ShadowHash.File(pinsPath);
            var pins = ShadowSourcePins.Read(pinsPath, target, architecture);
            var baseline = ShadowArtifactWriter.ReadVerifiedManifest<ShadowBaselineManifest>(baselinePath);
            ShadowWorkflowCompatibility.RequireSources(baseline.sourcePins, pins);
            var player = AssemblySnapshot.ReadAndVerify(ShadowHash.SafeChild(baselineRoot, baseline.playerInputSnapshot), true);
            var installed = ShadowWorkflowGeneration.Read(Path.Combine(baselineRoot, "Inventory"), target, architecture);
            installed.PairedGeneric();
            ShadowWorkflowGeneration.RequireLinked(installed, player, Path.Combine(baselineRoot, "Native/GameAssembly.dylib"));
            ShadowWorkflowFacade.Verify(Path.Combine(baselineRoot, baseline.playerInputSnapshot), player);
            var expected = ShadowWorkflowIdentity.FromVerified(baseline, baseline.sourcePins, player, installed,
                baselineHash, player.snapshotHash, ShadowHash.Text(player.nativeLibrarySha256 +
                    File.ReadAllText(Path.Combine(baselineRoot, "workflow-source.sha256"))));
            ShadowHash.Require(File.ReadAllText(Path.Combine(baselineRoot, "workflow-identity.json")) ==
                JsonUtility.ToJson(expected, true), "WorkflowIdentity", baselineRoot);
            string staging = ShadowArtifactWriter.Begin(destination);
            string snapshot;
            if (dllOnly)
                snapshot = AssemblySnapshot.CompileWithOptions(Path.Combine(staging, "Compile"), target, architecture,
                    pins, policy, defines, development);
            else
            {
                // The resource pipeline owns the sole compilation for a structural change.
                var settings = AssemblyShadowSettings.Instance;
                string root = ShadowResourceBaseline.Build(new ShadowResourceBuildRequest {
                    outputDirectory = Path.Combine(staging, "ResourceTarget"), target = target, architecture = architecture,
                    sourcePins = pins, policy = policy, extraScriptingDefines = defines, captureCompilerMode = true,
                    developmentBuild = development, resources = resourceMap ?? JsonUtility.FromJson<ShadowResourceBuildMap>(
                        File.ReadAllText(settings.resourceBuildMapPath))
                });
                var resources = ShadowResourceBaseline.ReadAndVerify(root, target, architecture);
                ShadowDelivery.RequireCompilerPath(resources.Receipt);
                snapshot = ShadowHash.SafeChild(root, resources.Receipt.compilerSnapshotPath);
            }
            var captured = AssemblySnapshot.ReadAndVerify(snapshot, false);
            ShadowSourcePins.RequireSameBuildSources(captured.sourcePins, pins);
            string output = Path.Combine(staging, "Analysis");
            var patch = ShadowPatchManifestBuilder.Analyze(new ShadowPatchBuildRequest {
                baselineManifestPath = baselinePath, outputDirectory = output, currentCompileSnapshot = snapshot,
                target = target, architecture = architecture, sourcePins = pins, policy = policy,
                patchId = patchId, dllOnly = dllOnly, includePdb = includePdb
            });
            ShadowHash.Require(patch.baselineManifestSha256 == baselineHash && ShadowHash.File(baselinePath) == baselineHash &&
                pinsHash == ShadowHash.File(pinsPath) && patch.compileSnapshotHash == captured.snapshotHash &&
                AssemblySnapshot.ReadAndVerify(snapshot, false).snapshotHash == captured.snapshotHash,
                "WorkflowDrift", "Compile, pins or baseline changed.");
            foreach (var entry in patch.closure)
            {
                var source = captured.assemblies.Single(a => AssemblyIdentityUtil.CanonicalName(a.name) ==
                    AssemblyIdentityUtil.CanonicalName(entry.name));
                ShadowHash.Require(source.sha256 == entry.sha256 &&
                    ShadowHash.File(ShadowHash.SafeChild(output, entry.dll)) == source.sha256, "WorkflowClosure", entry.name);
            }
            ShadowCompilerModeEvidence.ReadAndVerify(snapshot, development);
            string demandRoot = Path.Combine(staging, "Demand");
            var demand = ShadowWorkflowGeneration.Generate(demandRoot, snapshot, policy,
                patch.changedRoots, Path.Combine(baselineRoot, baseline.playerInputSnapshot,
                    ShadowLinkedPlayerEvidence.DirectoryName, "Assemblies"), development);
            var plan = demand.VerifiedPlan;
            ShadowHash.Require(plan.LoadOrder.Select(AssemblyIdentityUtil.CanonicalName).SequenceEqual(
                patch.loadOrder.Select(AssemblyIdentityUtil.CanonicalName)), "WorkflowDemandOrder", patchId);
            ShadowGenerationOutput.RequireCoverage(installed, demand);
            var generic = demand.PairedGeneric();
            string resourceTree = ResourceTree(staging, dllOnly, replaceAllBundles);
            var identity = ShadowWorkflowIdentity.FromVerified(baseline, pins, player, installed, baselineHash,
                captured.snapshotHash, ShadowHash.Text(ShadowHash.File(Path.Combine(output, "patch-analysis.json")) +
                    ShadowHash.File(Path.Combine(snapshot, ShadowCompilerModeEvidence.ReceiptName)) + inputs + demand.OutputHash + generic.OutputHash + resourceTree));
            ShadowWorkflowIdentity.Transition(expected, identity);
            ShadowWorkflowCompatibility.RequireSources(baseline.sourcePins, pins);
            ShadowArtifactWriter.Json(staging, "workflow-identity.json", identity);
            ShadowHash.Require(inputs == ShadowWorkflowInputs.Sources() && baselineTree == ShadowWorkflowInputs.Tree(baselineRoot),
                "WorkflowDrift", baselineRoot);
            ShadowWorkflowInputs.Tree(staging);
            ShadowArtifactWriter.Json(staging, "analysis.json", new Analysis {
                development = development, includeAnalysisPdb = includePdb, inputTreeSha256 = inputs,
                dllOnly = dllOnly, replaceAllBundles = replaceAllBundles, resourceTreeSha256 = resourceTree,
                demandOutputHash = demand.OutputHash, genericDemandHash = generic.OutputHash,
                compilerModeSha256 = ShadowHash.File(Path.Combine(snapshot, ShadowCompilerModeEvidence.ReceiptName)),
                workflowIdentitySha256 = ShadowHash.File(Path.Combine(staging, "workflow-identity.json")),
                baselineSha256 = baselineHash, snapshotHash = captured.snapshotHash,
                patchSha256 = ShadowHash.File(Path.Combine(output, "patch-analysis.json"))
            });
            RejectLinks(destination);
            ShadowArtifactWriter.Finish(staging, destination, "analysis.json");
            return destination;
        }
    }
}
