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
            public string baselineSha256, snapshotHash, patchSha256;
        }

        // A fresh working directory prevents reuse of session-selected compile output.
        // This operation never writes a deployment receipt.
        public static string CompileAndAnalyze(string destinationRoot, string patchId, string baselinePath,
            string pinsPath, BuildTarget target, string architecture, ShadowPolicyConfiguration policy,
            string[] defines, bool dllOnly, bool includePdb, bool development)
        {
            string destination = Output(destinationRoot, patchId);
            RejectLinks(baselinePath);
            RejectLinks(pinsPath);
            string baselineHash = ShadowHash.File(baselinePath);
            string pinsHash = ShadowHash.File(pinsPath);
            var pins = ShadowSourcePins.Read(pinsPath, target, architecture);
            var baseline = ShadowArtifactWriter.ReadVerifiedManifest<ShadowBaselineManifest>(baselinePath);
            ShadowSourcePins.RequireCompatible(baseline.sourcePins, pins);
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
            ShadowArtifactWriter.Json(staging, "analysis.json", new Analysis {
                baselineSha256 = baselineHash, snapshotHash = captured.snapshotHash,
                patchSha256 = ShadowHash.File(Path.Combine(output, "patch-analysis.json"))
            });
            RejectLinks(destination);
            ShadowArtifactWriter.Finish(staging, destination, "analysis.json");
            return destination;
        }
    }
}
