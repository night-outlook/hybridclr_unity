using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace HybridCLR.Editor.AssemblyShadow
{
    // Editor evidence only. The runtime's v1 and v2 wire formats remain unchanged.
    [Serializable]
    public sealed class ShadowWorkflowIdentity
    {
        public int schemaVersion = 1;
        public string runtimeContractId, nativeCapabilityInventoryId, toolchainProvenanceId, buildEvidenceId;

        static string Digest(string domain, params string[] values)
        {
            ShadowHash.Require(values.All(v => !string.IsNullOrWhiteSpace(v)), "ContractInput", domain);
            return ShadowHash.Text(domain + "/1" + string.Concat(values.Select(v =>
                "|" + v.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + v)));
        }

        static string Hash(string value)
        {
            ShadowHash.Require(Regex.IsMatch(value ?? "", @"\A[0-9a-f]{64}\z"), "ContractDigest", value);
            return value;
        }

        static string Pin(ShadowRepositoryPin pin)
        {
            ShadowHash.Require(pin != null && Regex.IsMatch(pin.revision ?? "", @"\A[0-9a-f]{40}\z"), "ContractPin", "Invalid revision");
            return Digest("source", pin.url, pin.revision);
        }

        internal static ShadowWorkflowIdentity FromVerified(ShadowBaselineManifest baseline, ShadowSourcePins pins,
            AssemblySnapshotReceipt player, ShadowGenerationOutput installed, string manifestHash, string snapshot, string artifact)
        {
            ShadowHash.Require(baseline.playerBuildGuid == player.buildGuid &&
                baseline.nativeLibrarySha256 == player.nativeLibrarySha256 && baseline.playerInputSnapshotHash == player.snapshotHash &&
                installed.Stage == "MethodBridge", "WorkflowPlayerIdentity", baseline.baselineBuildId);
            ShadowSourcePins.RequireSameBuildSources(player.sourcePins, baseline.sourcePins);
            ShadowHash.Require(player.sourcePins.schemaVersion == 1 && player.sourcePins.unityVersion == baseline.unityVersion &&
                player.sourcePins.target == baseline.target && player.sourcePins.architecture == baseline.architecture,
                "WorkflowPlayerPins", baseline.baselineBuildId);
            var api = player.assemblies.Single(a => AssemblyIdentityUtil.CanonicalName(a.name) == "hybridclr.runtime");
            return Create(baseline, pins, api.sha256, installed.OutputSha256, installed.OutputHash,
                baseline.policyHash, manifestHash, snapshot, artifact);
        }

        public static ShadowWorkflowIdentity Create(ShadowBaselineManifest baseline, ShadowSourcePins tools,
            string managedApiHash, string generatedAbiHash, string inventoryHash, string configurationHash,
            string baselineManifestHash, string snapshotHash, string artifactHash)
        {
            ShadowHash.Require(baseline != null && baseline.schemaVersion == 1 && baseline.semanticHashSchema == 1 &&
                baseline.metadataEncodingProfile2 != null && baseline.metadataEncodingProfile2.IsValid() &&
                baseline.sourcePins != null && baseline.sourcePins.schemaVersion == 1 && tools != null && tools.schemaVersion == 1,
                "ContractSchema", "Expected verified profile 2 baseline and explicit v1 sources.");
            var installed = baseline.sourcePins;
            var profile = baseline.metadataEncodingProfile2;
            var report = baseline.metadataCapacityReport2;
            Pin(installed.hybridclrUnity);
            Pin(installed.il2cppPlus);
            Pin(installed.hybridclr);
            Pin(tools.hybridclrUnity);
            ShadowHash.Require(report != null && report.schemaVersion == 2 &&
                baseline.nativeBudgetCapabilityVersion == MetadataCapacityProfile2.BudgetCapabilityVersion &&
                report.nativeBudgetCapabilityVersion == baseline.nativeBudgetCapabilityVersion &&
                report.profileVersion == profile.profileVersion && report.fitsPreliminary &&
                report.runtimeFinalizationRequired && !report.finalPageFitKnown &&
                profile.nativeSourceRevision == installed.hybridclr.revision &&
                report.nativeSourceRevision == profile.nativeSourceRevision &&
                report.nativeCodecHeaderSha256 == profile.nativeCodecHeaderSha256,
                "ContractEncoding", "Missing or inconsistent native encoding report.");
            ShadowHash.Require(baseline.unityVersion == installed.unityVersion && baseline.target == installed.target &&
                baseline.architecture == installed.architecture && baseline.runtimeAbiHash == installed.RuntimeAbiHash() &&
                installed.unityVersion == tools.unityVersion && installed.target == tools.target &&
                installed.architecture == tools.architecture && Pin(installed.hybridclr) == Pin(tools.hybridclr) &&
                Pin(installed.il2cppPlus) == Pin(tools.il2cppPlus) && installed.hybridclrUnity.url == tools.hybridclrUnity.url,
                "ContractTarget", "Incompatible installed runtime or source origin.");
            var runtime = Digest("runtime", baseline.unityVersion, baseline.target, baseline.architecture,
                Pin(installed.hybridclr), Pin(installed.il2cppPlus), profile.codecId, Hash(profile.nativeCodecHeaderSha256),
                Hash(baseline.nativeLibrarySha256), Hash(managedApiHash), Hash(generatedAbiHash));
            var capability = Digest("native", runtime, baseline.playerBuildGuid, Hash(inventoryHash));
            var provenance = Digest("tools", Pin(tools.hybridclrUnity), Pin(tools.demo), Pin(tools.hybridclr),
                Pin(tools.il2cppPlus), Hash(configurationHash));
            return new ShadowWorkflowIdentity {
                runtimeContractId = runtime, nativeCapabilityInventoryId = capability, toolchainProvenanceId = provenance,
                buildEvidenceId = Digest("evidence", runtime, capability, provenance, Hash(baselineManifestHash),
                    Hash(snapshotHash), Hash(artifactHash))
            };
        }

        // A transition identifies two endpoints for review. It confers no permission.
        public static void RequireSameToolchain(ShadowWorkflowIdentity installed, ShadowWorkflowIdentity candidate)
        {
            Transition(installed, candidate);
            ShadowHash.Require(installed.toolchainProvenanceId == candidate.toolchainProvenanceId,
                "ToolchainTransition", "Cross-toolchain usage requires a verified compatibility rule.");
        }

        public static string Transition(ShadowWorkflowIdentity installed, ShadowWorkflowIdentity candidate)
        {
            ShadowHash.Require(installed != null && candidate != null && installed.schemaVersion == 1 &&
                candidate.schemaVersion == 1 && Hash(installed.runtimeContractId) == candidate.runtimeContractId &&
                Hash(installed.nativeCapabilityInventoryId) == candidate.nativeCapabilityInventoryId,
                "ContractMismatch", "Runtime or installed capabilities changed.");
            return Digest("transition", installed.runtimeContractId, installed.nativeCapabilityInventoryId,
                Hash(installed.toolchainProvenanceId), Hash(candidate.toolchainProvenanceId));
        }
    }
}
