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
        private sealed class Analysis
        {
            public int schemaVersion = 1;
            public string disposition = "NotDeployable";
            public bool development;
            public string baselineSha256, snapshotHash, patchSha256, compilerModeSha256, workflowIdentitySha256, inputTreeSha256;
        }

        // A fresh working directory prevents reuse of session-selected compile output.
        // This operation never writes a deployment receipt.
        public static string CompileAndAnalyze(string destinationRoot, string patchId, string baselinePath,
            string pinsPath, BuildTarget target, string architecture, ShadowPolicyConfiguration policy,
            string[] defines, bool dllOnly, bool includePdb, bool development)
        {
            using (ShadowWorkflowInputs.Acquire())
                return AnalyzeLocked(destinationRoot, patchId, baselinePath, pinsPath, target, architecture, policy,
                    defines, dllOnly, includePdb, development);
        }

        static string AnalyzeLocked(string destinationRoot, string patchId, string baselinePath,
            string pinsPath, BuildTarget target, string architecture, ShadowPolicyConfiguration policy,
            string[] defines, bool dllOnly, bool includePdb, bool development)
        {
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
            ShadowWorkflowGeneration.RequireLinked(installed, player);
            ShadowWorkflowFacade.Verify(Path.Combine(baselineRoot, baseline.playerInputSnapshot), player);
            var expected = ShadowWorkflowIdentity.FromVerified(baseline, baseline.sourcePins, player, installed,
                baselineHash, player.snapshotHash, player.nativeLibrarySha256);
            ShadowHash.Require(File.ReadAllText(Path.Combine(baselineRoot, "workflow-identity.json")) ==
                JsonUtility.ToJson(expected, true), "WorkflowIdentity", baselineRoot);
            string staging = ShadowArtifactWriter.Begin(destination);
            string snapshot = AssemblySnapshot.CompileWithOptions(Path.Combine(staging, "Compile"), target, architecture, pins, policy, defines, development);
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
            var identity = ShadowWorkflowIdentity.FromVerified(baseline, pins, player, installed, baselineHash,
                captured.snapshotHash, ShadowHash.File(Path.Combine(output, "patch-analysis.json")));
            ShadowWorkflowIdentity.Transition(expected, identity);
            ShadowWorkflowCompatibility.RequireSources(baseline.sourcePins, pins);
            ShadowArtifactWriter.Json(staging, "workflow-identity.json", identity);
            ShadowHash.Require(inputs == ShadowWorkflowInputs.Sources() && baselineTree == ShadowWorkflowInputs.Tree(baselineRoot),
                "WorkflowDrift", baselineRoot);
            ShadowWorkflowInputs.Tree(staging);
            ShadowArtifactWriter.Json(staging, "analysis.json", new Analysis {
                development = development, inputTreeSha256 = inputs,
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
