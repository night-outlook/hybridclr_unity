using System;
using System.IO;
using System.Linq;
using System.Text;
using HybridCLR.Editor.Commands;
using UnityEditor;

namespace HybridCLR.Editor.AssemblyShadow
{
    // Generate from one immutable compiler snapshot. The marker is emitted into the same
    // translation unit as the bridge tables. It is checked against the successful Player.
    internal static class ShadowWorkflowGeneration
    {
        const string Bridge = "MethodBridge.cpp";
        internal static ShadowGenerationOutput Generate(string root, string snapshot, ShadowPolicyConfiguration policy,
            string[] roots, string stripped, bool development)
        {
            var receipt = AssemblySnapshot.ReadAndVerify(snapshot, false);
            ShadowCompilerModeEvidence.ReadAndVerify(snapshot, development);
            var ordinary = FixedOrdinary(snapshot, receipt, false, SettingsUtil.HotUpdateAssemblyNamesExcludePreserved.ToArray())
                .Select(x => ShadowHash.SafeChild(snapshot, ShadowReflectionBindingEvidence.FixedImageSnapshotPath(x.sha256))).ToArray();
            var plan = ShadowGenerationPlan.CreateCore(Path.Combine(root, "Plan"), snapshot, policy, roots, ordinary, true);
            var collisions = Directory.GetFiles(stripped, "*.dll").Select(Path.GetFileNameWithoutExtension)
                .Select(AssemblyIdentityUtil.CanonicalName).Intersect(plan.SelectedNames.Select(AssemblyIdentityUtil.CanonicalName))
                .OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var aot = ShadowGenerationAotInputs.Capture(Path.Combine(root, "Aot"), plan, stripped, collisions);
            AOTReferenceGeneratorCommand.GenerateWithProviders(plan, aot, Path.Combine(root, "GenericReferences.cs"),
                ShadowWorkflowFacade.ReadCurrent(EditorUserBuildSettings.activeBuildTarget).CopyBytes());
            var output = MethodBridgeGeneratorCommand.GenerateMethodBridgeAndReversePInvokeWrapper(plan, aot,
                Path.Combine(SettingsUtil.TemplatePathInPackage, Bridge + ".tpl"), Path.Combine(root, Bridge), development);
            ShadowHash.Require(output.PlanHash == plan.PlanHash && plan.Receipt.snapshotHash == receipt.snapshotHash,
                "WorkflowGeneration", root);
            return output;
        }

        // This profile admits only immutable guarded loads. Compiler and filtered
        // modules identify providers, but their bytes are not the runtime images.
        internal static MetadataCapacityProfile2Input[] FixedOrdinary(string root, AssemblySnapshotReceipt receipt,
            bool player, string[] names)
        {
            var config = ShadowReflectionBindingEvidence.ReadAndVerify(root, receipt, player);
            var images = ShadowReflectionBindingEvidence.ReadFixedImages(root, config);
            var rows = images.Select(pair => {
                using (var module = dnlib.DotNet.ModuleDefMD.Load(pair.Value))
                    return new MetadataCapacityProfile2Input { name = module.Assembly.Name.String,
                        dllSize = (ulong)pair.Value.Length, sha256 = ShadowHash.Bytes(pair.Value) };
            }).ToArray();
            var keys = names.Select(AssemblyIdentityUtil.CanonicalName).ToArray();
            ShadowHash.Require(keys.Distinct().Count() == keys.Length && rows.Length == keys.Length &&
                keys.All(key => rows.Count(row => AssemblyIdentityUtil.CanonicalName(row.name) == key) == 1),
                "WorkflowFixedOrdinary", "Every ordinary image requires one fixed runtime binding.");
            return keys.Select(key => rows.Single(row => AssemblyIdentityUtil.CanonicalName(row.name) == key)).ToArray();
        }

        internal static ShadowGenerationOutput Read(string root, BuildTarget target, string architecture)
        {
            var plan = ShadowGenerationPlan.ReadAndVerify(Path.Combine(root, "Plan"), target, architecture);
            var aot = ShadowGenerationAotInputs.ReadAndVerify(Path.Combine(root, "Aot"), plan);
            return ShadowGenerationOutput.ReadAndVerify(Path.Combine(root, Bridge + ".generation.json"), plan, aot);
        }

        internal static ShadowGenerationOutput Generic(string root, BuildTarget target, string architecture)
        {
            var plan = ShadowGenerationPlan.ReadAndVerify(Path.Combine(root, "Plan"), target, architecture);
            var aot = ShadowGenerationAotInputs.ReadAndVerify(Path.Combine(root, "Aot"), plan);
            return ShadowGenerationOutput.ReadAndVerify(Path.Combine(root, "GenericReferences.cs.generation.json"), plan, aot);
        }

        internal static string Marker(ShadowGenerationOutput output)
        {
            var facade = ShadowWorkflowFacade.ReadCurrent(EditorUserBuildSettings.activeBuildTarget);
            string root = Path.GetDirectoryName(output.ReceiptPath);
            string generic = ShadowHash.File(Path.Combine(root, "GenericReferences.cs.generation.json"));
            return "AssemblyShadow.MethodBridge.2:" + output.OutputHash + ":" + output.OutputSha256 +
                ":" + ShadowHash.Text(facade.profile + "|" + facade.sha256 + "|" + generic);
        }

        internal static void RequireLinked(ShadowGenerationOutput output, AssemblySnapshotReceipt player)
        {
            RequireLinked(output, player, player.nativeLibraryPath);
        }

        internal static void RequireLinked(ShadowGenerationOutput output, AssemblySnapshotReceipt player, string native)
        {
            ShadowWorkflow.RejectLinks(native);
            byte[] library = File.ReadAllBytes(native);
            ShadowHash.Require(player.playerBuildSucceeded && player.nativeLibrarySha256 == ShadowHash.Bytes(library),
                "WorkflowBridgeLink", native);
            ShadowLinkedBridge.Verify(library, output);
        }

        internal static IDisposable Install(string root, ShadowGenerationOutput output)
        {
            return new BridgeScope(Path.Combine(SettingsUtil.GeneratedCppDir, Bridge), Path.Combine(root, Bridge), output);
        }

        sealed class BridgeScope : IDisposable
        {
            readonly string path, installed;
            readonly byte[] previous;
            internal BridgeScope(string path, string source, ShadowGenerationOutput output)
            {
                this.path = path;
                ShadowWorkflow.RejectLinks(path);
                previous = File.ReadAllBytes(path);
                byte[] generated = File.ReadAllBytes(source);
                ShadowHash.Require(ShadowHash.Bytes(generated) == output.OutputSha256, "WorkflowBridgeChanged", source);
                var stamp = Encoding.ASCII.GetBytes("\nextern \"C\" __attribute__((used,visibility(\"default\"))) " +
                    "const char g_AssemblyShadowInventory[] = \"" + Marker(output) + "\";\n");
                byte[] next = generated.Concat(stamp).ToArray();
                installed = ShadowHash.Bytes(next);
                Replace(next);
            }

            void Replace(byte[] bytes)
            {
                string temporary = path + "." + Guid.NewGuid().ToString("N");
                File.WriteAllBytes(temporary, bytes);
                File.Replace(temporary, path, null);
            }

            public void Dispose()
            {
                ShadowHash.Require(ShadowHash.File(path) == installed, "WorkflowBridgeChanged", path);
                Replace(previous);
                ShadowHash.Require(ShadowHash.File(path) == ShadowHash.Bytes(previous), "WorkflowBridgeRestore", path);
            }
        }
    }
}
