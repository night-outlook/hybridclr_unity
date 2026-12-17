using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace HybridCLR.Editor.AssemblyShadow
{
    // Projects without reflection bindings still need an actual forwarding facade.
    // Keep this evidence outside the legacy snapshot and require the exact current Editor.
    [Serializable]
    internal sealed class ShadowWorkflowFacade
    {
        const string Receipt = "workflow-facade.json";
        const string Payload = "workflow-facade.bytes";
        public int schemaVersion = 1;
        public string profile, sha256, unityVersion, target, architecture, buildGuid, nativeSha256, snapshotHash;
        [NonSerialized] private byte[] bytes;
        internal byte[] CopyBytes() => (byte[])bytes.Clone();

        internal static ShadowWorkflowFacade ReadCurrent(BuildTarget target)
        {
            string profile;
            string path = ShadowReflectionBindingLinkedEvidence.RuntimeFacadePath(target, out profile);
            var data = File.ReadAllBytes(path);
            return new ShadowWorkflowFacade { profile = profile, bytes = data, sha256 = ShadowHash.Bytes(data),
                target = target.ToString(), unityVersion = Application.unityVersion };
        }

        private void Bind(AssemblySnapshotReceipt player)
        {
            ShadowHash.Require(player.playerBuildSucceeded && player.target == target && player.unityVersion == unityVersion &&
                player.linkedPlayerReceipt.buildGuid == player.buildGuid && player.linkedPlayerReceipt.nativeLibrarySha256 == player.nativeLibrarySha256,
                "WorkflowFacadePlayer", target);
            architecture = player.architecture;
            buildGuid = player.buildGuid;
            nativeSha256 = player.nativeLibrarySha256;
            snapshotHash = player.snapshotHash;
        }

        internal void Capture(string root, AssemblySnapshotReceipt player)
        {
            Bind(player);
            var after = ReadCurrent(EditorUserBuildSettings.activeBuildTarget);
            ShadowHash.Require(after.profile == profile && after.sha256 == sha256, "WorkflowFacadeChanged", profile);
            File.WriteAllBytes(Path.Combine(root, Payload), bytes);
            ShadowArtifactWriter.Json(root, Receipt, this);
        }

        internal static byte[] Verify(string snapshot, AssemblySnapshotReceipt player)
        {
            var root = Path.GetDirectoryName(Path.GetFullPath(snapshot));
            var data = Path.Combine(root, Payload);
            var receipt = Path.Combine(root, Receipt);
            ShadowWorkflow.RejectLinks(data);
            ShadowWorkflow.RejectLinks(receipt);
            var actual = ReadCurrent(EditorUserBuildSettings.activeBuildTarget);
            actual.Bind(player);
            ShadowHash.Require(File.ReadAllText(receipt) == JsonUtility.ToJson(actual, true) &&
                ShadowHash.File(data) == actual.sha256, "WorkflowFacadeChanged", root);
            return actual.bytes;
        }
    }
}
