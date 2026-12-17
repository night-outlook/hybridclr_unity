using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HybridCLR.Editor.Commands;
using UnityEditor;
using UnityEngine;

namespace HybridCLR.Editor.AssemblyShadow
{
    // Candidate packages have no receipt. Only a second Editor process can promote a verified copy.
    public static class ShadowDelivery
    {
        [Serializable]
        sealed class FileEntry
        {
            public string path, sha256;
            public long size;
        }

        [Serializable]
        sealed class CatalogEntry
        {
            public string name, baselineSha256, sha256;
            public string[] assets, dependencies;
            public bool replaced;
        }

        [Serializable]
        sealed class Manifest
        {
            public int schemaVersion = 1;
            public string scope = "UnsignedDevelopmentOnly";
            public bool runtimeFinalizationRequired = true;
            public string patchId, baselineBuildId, baselineSha256, nativeSha256, snapshotHash;
            public string layoutSha256, capacitySha256, demandHash, genericHash, resourceReceiptSha256;
            public string[] changedRoots, loadOrder, affectedBundles, requiredBundles;
            public bool replaceAllBundles, includeAnalysisPdb;
            public string symbolPolicy = "AvailableInAnalysisOnly";
            public ShadowWorkflowIdentity identity;
            public FileEntry[] files;
            public CatalogEntry[] catalog;
            public MetadataCapacityProfile2PreliminaryReport capacity;
            public string[] consistentAotMetadata;
            public MetadataCapacityProfile2Input[] fixedOrdinaryImages;
            public ulong ordinaryBytes, closureBytes, supplementalBytes, combinedBytes, combinedLimit;
            public CoverageReport coverage;
            public string catalogSha256, resourceAbiHash, resourceIndexHash;
        }

        [Serializable]
        sealed class CoverageReport
        {
            public string installed, required, layout;
            public bool structuralAbi, runtimeKeys, preliminaryBudget, catalogVerified;
            public int managedToNative, nativeToManaged, adjustThunks, reverseSlots, structs;
        }

        [Serializable]
        sealed class Receipt
        {
            public int schemaVersion = 1;
            public string scope = "UnsignedDevelopmentOnly";
            public string manifestSha256, contentSha256;
            public int preparedBy, verifiedBy;
        }

        [MenuItem("HybridCLR/Assembly Shadow/Prepare Unsigned Candidate", false, 506)]
        public static void Prepare() { Execute(false); }

        [MenuItem("HybridCLR/Assembly Shadow/Reopen Development Candidate", false, 507)]
        public static void Reopen() { Execute(true); }

        static void Execute(bool reopen)
        {
            using (ShadowWorkflowInputs.Acquire())
            {
                var settings = AssemblyShadowSettings.Instance;
                ShadowHash.Require(settings.enableAssemblyShadow, "FeatureDisabled", "Enable Shadow.");
                AssemblyShadowSettingsUtil.ValidateSettingsOrThrow(settings);
                var target = EditorUserBuildSettings.activeBuildTarget;
                var id = AssemblyShadowBuildCommands.WorkflowArgument("-shadowPatchId", settings.patchId);
                var root = Path.Combine(settings.patchOutputRoot, target.ToString());
                var analysis = ShadowWorkflow.Output(root, id);
                var baseline = AssemblyShadowBuildCommands.WorkflowArgument("-shadowBaselineManifest",
                    string.IsNullOrEmpty(settings.baselineManifestPath) ? ShadowBuildSession.Load().baselineManifestPath : settings.baselineManifestPath);
                string candidate = ShadowWorkflow.Output(Path.Combine(root, "Candidates"), id);
                string destination = reopen ? ShadowWorkflow.Output(Path.Combine(root, "Development"), id) : candidate;
                int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                string session = "ShadowPrepared." + ShadowHash.Text(candidate);
                string pendingTree = reopen ? CheckCandidate(candidate, session, pid) : null;
                ShadowHash.Require(!Directory.Exists(destination) && !File.Exists(destination),
                    "ArtifactExists", destination);
                string staging = ShadowArtifactWriter.Begin(ShadowWorkflow.Output(Path.Combine(root, "Staging"), id));
                string payload = Path.Combine(staging, "Content");
                Directory.CreateDirectory(payload);
                Receipt verified = null;
                string tree = ShadowWorkflowInputs.Tree(analysis);
                string original = ShadowWorkflowInputs.Tree(Path.GetDirectoryName(Path.GetFullPath(baseline)));
                string inputs = ShadowWorkflowInputs.Sources();
                var manifest = Derive(analysis, id, baseline, target, settings, inputs, staging, payload);
                ShadowArtifactWriter.Json(payload, "deployment.json", manifest);
                string content = ShadowWorkflowInputs.Tree(payload);
                string digest = ShadowHash.File(Path.Combine(payload, "deployment.json"));
                if (!reopen)
                {
                    SessionState.SetBool(session, true);
                    ShadowArtifactWriter.Json(staging, "candidate.json", new Receipt {
                        preparedBy = pid, manifestSha256 = digest, contentSha256 = content });
                }
                else
                {
                    ShadowHash.Require(pendingTree == ShadowWorkflowInputs.Tree(candidate), "DeliveryCandidate", id);
                    string pending = Path.Combine(candidate, "candidate.json");
                    var record = JsonUtility.FromJson<Receipt>(File.ReadAllText(pending));
                    ShadowHash.Require(record != null && record.preparedBy > 0 && record.preparedBy != pid &&
                        record.verifiedBy == 0 && record.schemaVersion == 1 && record.scope == "UnsignedDevelopmentOnly" &&
                        record.manifestSha256 == digest && record.contentSha256 == content &&
                        File.ReadAllText(pending) == JsonUtility.ToJson(record, true) &&
                        !File.Exists(Path.Combine(candidate, "development-ready.json")) &&
                        ShadowWorkflowInputs.Tree(Path.Combine(candidate, "Content")) == content,
                        "DeliveryReopen", "Fresh process and exact complete package required.");
                    record.verifiedBy = pid;
                    verified = record;
                }
                ShadowHash.Require(tree == ShadowWorkflowInputs.Tree(analysis) &&
                    original == ShadowWorkflowInputs.Tree(Path.GetDirectoryName(Path.GetFullPath(baseline))) &&
                    inputs == ShadowWorkflowInputs.Sources() && content == ShadowWorkflowInputs.Tree(payload),
                    "DeliveryDrift", id);
                ShadowWorkflow.RejectLinks(destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                // Only committed content can receive a marker. Interruption before
                // the final rename leaves an unready directory, never a staged receipt.
                Directory.Move(staging, destination);
                if (verified != null)
                {
                    string committed = Path.Combine(destination, "Content");
                    ShadowHash.Require(content == ShadowWorkflowInputs.Tree(committed),
                        "DeliveryDrift", committed);
                    string pending = ".receipt-" + Guid.NewGuid().ToString("N");
                    ShadowArtifactWriter.Json(destination, pending, verified);
                    File.Move(Path.Combine(destination, pending), Path.Combine(destination, "development-ready.json"));
                }
                Debug.Log("[AssemblyShadow] " + (reopen ? "Unsigned development readback " : "Pending candidate ") + digest);
            }
        }

        internal static string CheckCandidate(string candidate, string session, int pid)
        {
            string tree = ShadowWorkflowInputs.Tree(candidate);
            ShadowHash.Require(!SessionState.GetBool(session, false) &&
                Directory.GetFileSystemEntries(candidate).Length == 2, "DeliveryCandidate", candidate);
            var record = JsonUtility.FromJson<Receipt>(File.ReadAllText(Path.Combine(candidate, "candidate.json")));
            string path = Path.Combine(candidate, "Content");
            ShadowHash.Require(record != null && record.preparedBy > 0 && record.preparedBy != pid &&
                record.verifiedBy == 0 && record.scope == "UnsignedDevelopmentOnly" &&
                record.manifestSha256 == ShadowHash.File(Path.Combine(path, "deployment.json")) &&
                record.contentSha256 == ShadowWorkflowInputs.Tree(path), "DeliveryCandidate", candidate);
            return tree;
        }

        internal static void RequireKeys(GenerationAbiEntry[] installed, GenerationAbiEntry[] required, string table, string[] assemblies)
        {
            var provided = installed.ToDictionary(x => x.key, StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in required)
            {
                int count = provided.TryGetValue(row.key, out var entry) && row.abi == entry.abi ? entry.capacity : 0;
                ShadowHash.Require(seen.Add(row.key) && row.capacity > 0 && count >= row.capacity,
                    "DeliveryCapability", table + " key " + row.key + " requires " + row.capacity + ", provided " +
                    count + " for " + string.Join(", ", assemblies) + ". Rebuild the Player with matching bridge support.");
            }
        }

        static void Add(List<FileEntry> entries, string source, string root, string path, string hash)
        {
            ShadowWorkflow.RejectLinks(source);
            ShadowHash.Require(!entries.Any(e => string.Equals(e.path, path, StringComparison.OrdinalIgnoreCase)),
                "DeliveryCollision", path);
            ShadowArtifactWriter.CopyVerified(source, root, path, hash);
            entries.Add(new FileEntry { path = path, sha256 = hash, size = new FileInfo(source).Length });
        }

        static Manifest Derive(string analysis, string id, string baselinePath, BuildTarget target,
            AssemblyShadowSettings settings, string inputs, string staging, string payload)
        {
            var summary = ShadowArtifactWriter.ReadVerifiedManifest<ShadowWorkflow.Analysis>(Path.Combine(analysis, "analysis.json"));
            string baselineRoot = Path.GetDirectoryName(Path.GetFullPath(baselinePath));
            string arch = settings.architecture;
            ShadowWorkflow.RejectLinks(baselinePath);
            ShadowWorkflow.RejectLinks(settings.sourcePinFile);
            ShadowHash.Require(Path.GetFullPath(settings.sourcePinFile) == Path.GetFullPath("ProjectSettings/AssemblyShadowSourcePins.json"),
                "WorkflowPins", settings.sourcePinFile);
            var pins = ShadowSourcePins.Read(settings.sourcePinFile, target, arch);
            var baseline = ShadowArtifactWriter.ReadVerifiedManifest<ShadowBaselineManifest>(baselinePath);
            ShadowWorkflowCompatibility.RequireSources(baseline.sourcePins, pins);
            ShadowHash.Require(summary.includeAnalysisPdb == settings.includePdbInDevelopmentPatch &&
                summary.schemaVersion == 1 && summary.disposition == "NotDeployable" &&
                summary.inputTreeSha256 == inputs && summary.baselineSha256 == ShadowHash.File(baselinePath) &&
                baseline.playerInputSnapshot == "PlayerInputs" && baseline.resourceBaselinePath == "ResourceInputs",
                "DeliveryInputs", id);
            string linked = Path.Combine(baselineRoot, "PlayerInputs");
            CheckFixedFiles(linked, baseline.metadataCapacityReport2.inputs);
            var player = AssemblySnapshot.ReadAndVerify(linked, true);
            ShadowWorkflowFacade.Verify(linked, player);
            ShadowHash.Require(target == BuildTarget.StandaloneOSX && arch == "arm64" && summary.development &&
                ((BuildOptions)player.playerBuildOptions & BuildOptions.Development) != 0,
                "DeliveryProfile", "Only macOS arm64 Development Players are supported.");
            var reservation = ShadowBaselineManifestBuilder.Reservation(linked, player, out var profile, true);
            ShadowHash.Require(reservation.admissionAccepted &&
                JsonUtility.ToJson(reservation) == JsonUtility.ToJson(baseline.metadataCapacityReport2) &&
                JsonUtility.ToJson(profile) == JsonUtility.ToJson(baseline.metadataEncodingProfile2),
                "DeliveryReservation", "Player ordinary metadata reservation or native codec differs.");
            var ordinary = reservation.inputs;
            string inventory = Path.Combine(baselineRoot, "Inventory");
            var installed = ShadowWorkflowGeneration.Read(inventory, target, arch);
            ShadowWorkflowGeneration.RequireLinked(installed, player, Path.Combine(baselineRoot, "Native/GameAssembly.dylib"));
            var original = ShadowWorkflowIdentity.FromVerified(baseline, baseline.sourcePins, player, installed,
                summary.baselineSha256, player.snapshotHash, ShadowHash.Text(player.nativeLibrarySha256 +
                    File.ReadAllText(Path.Combine(baselineRoot, "workflow-source.sha256"))));
            ShadowHash.Require(JsonUtility.ToJson(original, true) == File.ReadAllText(Path.Combine(baselineRoot, "workflow-identity.json")),
                "DeliveryBaseline", id);
            bool resources = Directory.Exists(Path.Combine(analysis, "ResourceTarget"));
            ShadowHash.Require(summary.dllOnly == !resources && summary.resourceTreeSha256 ==
                ShadowWorkflow.ResourceTree(analysis, summary.dllOnly, summary.replaceAllBundles),
                "DeliveryResourceBinding", id);
            string snapshot = Path.Combine(analysis, resources ? "ResourceTarget/CompilerInputs" : "Compile/Snapshot");
            var captured = AssemblySnapshot.ReadAndVerify(snapshot, false);
            ShadowSourcePins.RequireSameBuildSources(captured.sourcePins, pins);
            ShadowCompilerModeEvidence.ReadAndVerify(snapshot, summary.development);
            ShadowHash.Require(captured.snapshotHash == summary.snapshotHash && summary.development == installed.Development &&
                ShadowHash.File(Path.Combine(snapshot, ShadowCompilerModeEvidence.ReceiptName)) == summary.compilerModeSha256,
                "DeliveryCompile", id);
            var policy = AssemblyShadowSettingsUtil.CreatePolicyConfiguration(target);
            string work = staging + ".evidence";
            var output = Path.Combine(work, "Analysis");
            var patch = ShadowPatchManifestBuilder.Analyze(new ShadowPatchBuildRequest {
                baselineManifestPath = baselinePath, outputDirectory = output, currentCompileSnapshot = snapshot,
                target = target, architecture = arch, sourcePins = pins, policy = policy, patchId = id,
                dllOnly = !resources, includePdb = settings.includePdbInDevelopmentPatch
            });
            var capacity = patch.metadataCapacityReport2;
            ShadowHash.Require(capacity != null && capacity.admissionAccepted && capacity.fitsPreliminary &&
                capacity.runtimeFinalizationRequired && !capacity.finalPageFitKnown &&
                patch.baselineManifestSha256 == summary.baselineSha256 && patch.compileSnapshotHash == summary.snapshotHash &&
                patch.closure.Length != 0 && patch.closure.Length == patch.loadOrder.Length &&
                ShadowHash.File(Path.Combine(output, "patch-analysis.json")) == summary.patchSha256 &&
                ShadowWorkflowInputs.Tree(Path.Combine(analysis, "Analysis")) == ShadowWorkflowInputs.Tree(output),
                "DeliveryReanalysis", id);

            // Recompute demand in this process. Never accept an edited inventory as a proof of coverage.
            string request = Path.Combine(work, "Demand");
            var demand = ShadowWorkflowGeneration.Generate(request, snapshot, policy, patch.changedRoots,
                Path.Combine(linked, ShadowLinkedPlayerEvidence.DirectoryName, "Assemblies"), summary.development);
            var generic = demand.PairedGeneric();
            var plan = demand.VerifiedPlan;
            ShadowHash.Require(plan.LoadOrder.Select(AssemblyIdentityUtil.CanonicalName).SequenceEqual(
                patch.loadOrder.Select(AssemblyIdentityUtil.CanonicalName)) && plan.Receipt.snapshotHash == captured.snapshotHash,
                "DeliveryOrder", id);
            RequireOrdinary(ordinary, installed.VerifiedPlan);
            RequireOrdinary(ordinary, plan);
            var claimed = Path.Combine(analysis, "Demand");
            var oldDemand = ShadowWorkflowGeneration.Read(claimed, target, arch);
            RequireOrdinary(ordinary, oldDemand.VerifiedPlan);
            var prior = oldDemand.VerifiedPlan.Receipt;
            ShadowHash.Require(prior.snapshotHash == captured.snapshotHash &&
                prior.snapshotReceiptSha256 == plan.Receipt.snapshotReceiptSha256 &&
                prior.policySha256 == plan.Receipt.policySha256 && prior.explicitRoots.SequenceEqual(plan.Receipt.explicitRoots) &&
                prior.loadOrder.SequenceEqual(plan.Receipt.loadOrder), "DeliveryPlanEvidence", id);
            var oldGeneric = oldDemand.PairedGeneric();
            ShadowHash.Require(summary.demandOutputHash == oldDemand.OutputHash && summary.genericDemandHash == oldGeneric.OutputHash &&
                demand.OutputSha256 == oldDemand.OutputSha256 && generic.OutputSha256 == oldGeneric.OutputSha256,
                "DeliveryDemand", id);
            ShadowGenerationOutput.RequireCoverage(installed, demand);
            var needs = demand.Tables;
            var installedRows = installed.Tables;
            RequireKeys(installedRows.managedToNative, needs.managedToNative, "M2N", patch.loadOrder);
            RequireKeys(installedRows.nativeToManaged, needs.nativeToManaged, "N2M", patch.loadOrder);
            RequireKeys(installedRows.adjustThunks, needs.adjustThunks, "AdjustThunk", patch.loadOrder);
            RequireKeys(installedRows.reversePInvoke, needs.reversePInvoke, "ReversePInvoke", patch.loadOrder);
            RequireKeys(installedRows.structMappings, needs.structMappings, "Struct", patch.loadOrder);
            ShadowHash.Require(needs.calli.Length == 0 && needs.nativeCallSignatures.Length == 0,
                "DeliveryUnsupported", "Native pointer dispatch is outside the supported development profile.");
            var types = generic.Receipt;
            var available = installed.PairedGeneric().Receipt;
            ShadowHash.Require(!types.aotTypes.Except(available.aotTypes).Any() &&
                !types.aotMethods.Except(available.aotMethods).Any() &&
                !types.emittedAssemblyNames.Except(available.emittedAssemblyNames).Any(),
                "DeliveryGenericDemand", "Additional AOT generic support requires a new Player.");
            var identity = ShadowWorkflowIdentity.FromVerified(baseline, pins, player, installed, summary.baselineSha256,
                captured.snapshotHash, ShadowHash.Text(summary.patchSha256 + summary.compilerModeSha256 + inputs +
                    summary.demandOutputHash + summary.genericDemandHash + summary.resourceTreeSha256));
            ShadowWorkflowIdentity.Transition(original, identity);
            string evidence = Path.Combine(analysis, "workflow-identity.json");
            ShadowHash.Require(summary.workflowIdentitySha256 == ShadowHash.File(evidence) &&
                JsonUtility.ToJson(identity, true) == File.ReadAllText(evidence), "DeliveryIdentity", id);
            var files = new List<FileEntry>();
            foreach (string name in patch.loadOrder)
            {
                var entry = patch.closure.Single(x => x.name == name);
                string file = Path.GetFileName(ShadowWorkflow.Output(payload, name + ".dll"));
                ShadowHash.Require(entry.dll == "DLLs/" + file, "DeliveryFile", name);
                Add(files, Path.Combine(output, entry.dll), payload, entry.dll, entry.sha256);
            }
            var providers = types.emittedAssemblyNames.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            ulong supplemental = AddMetadata(providers, types, player.linkedPlayerReceipt, linked, files, payload);
            CheckEnvelope(reservation.aggregateDllBytes, capacity.aggregateDllBytes, supplemental);
            var receipt = Resources(analysis, baselineRoot, target, arch, baseline, patch, files, payload,
                summary.replaceAllBundles, out var catalog, out var effective);
            return new Manifest { patchId = id, baselineBuildId = baseline.baselineBuildId,
                baselineSha256 = summary.baselineSha256, nativeSha256 = player.nativeLibrarySha256,
                snapshotHash = captured.snapshotHash, identity = identity, changedRoots = patch.changedRoots,
                fixedOrdinaryImages = ordinary, ordinaryBytes = reservation.aggregateDllBytes, closureBytes = capacity.aggregateDllBytes,
                combinedBytes = reservation.aggregateDllBytes + capacity.aggregateDllBytes + supplemental,
                combinedLimit = MetadataCapacityProfile2.AggregateDllEnvelopeBytes,
                consistentAotMetadata = providers, supplementalBytes = supplemental, capacity = capacity,
                coverage = new CoverageReport {
                    installed = installed.OutputHash, required = demand.OutputHash,
                    layout = ShadowHash.File(Path.Combine(output, NativeLayoutAdmissionSnapshot.ReportName)),
                    structuralAbi = true, runtimeKeys = true, preliminaryBudget = capacity.admissionAccepted,
                    catalogVerified = true, managedToNative = needs.managedToNative.Length,
                    nativeToManaged = needs.nativeToManaged.Length, adjustThunks = needs.adjustThunks.Length,
                    reverseSlots = needs.reversePInvoke.Sum(x => x.capacity), structs = needs.structMappings.Length
                },
                catalog = catalog, catalogSha256 = effective.unityCatalogSha256,
                resourceAbiHash = effective.resourceAbiHash, resourceIndexHash = effective.resourceIndexHash,
                loadOrder = patch.loadOrder, requiredBundles = patch.resourceBundlesRequired, files = files.ToArray(),
                includeAnalysisPdb = summary.includeAnalysisPdb, replaceAllBundles = summary.replaceAllBundles,
                affectedBundles = catalog.Where(x => x.replaced).Select(x => x.name).ToArray(),
                layoutSha256 = ShadowHash.File(Path.Combine(output, NativeLayoutAdmissionSnapshot.ReportName)),
                capacitySha256 = ShadowHash.Text(JsonUtility.ToJson(capacity)), demandHash = summary.demandOutputHash,
                genericHash = summary.genericDemandHash, resourceReceiptSha256 = receipt };
        }

        internal static void CheckFixedFiles(string linked, MetadataCapacityProfile2Input[] expected)
        {
            foreach (var row in expected)
            {
                string file = ShadowHash.SafeChild(linked, ShadowReflectionBindingEvidence.FixedImageSnapshotPath(row.sha256));
                ShadowHash.Require(File.Exists(file), "DeliveryOrdinaryMissing", row.name);
                ulong length = (ulong)new FileInfo(file).Length;
                ShadowHash.Require(length <= MetadataCapacityProfile2.MaxDllBytes, "DeliveryOrdinaryCapacity", row.name);
                ShadowHash.Require(length == row.dllSize && ShadowHash.File(file) == row.sha256,
                    "DeliveryFixedOrdinary", row.name);
            }
        }

        internal static void RequireOrdinary(MetadataCapacityProfile2Input[] expected, VerifiedGenerationPlan plan)
        {
            var selected = plan.Receipt.images.Where(x => x.role == "Ordinary").ToArray();
            ShadowHash.Require(plan.Receipt.kind == ShadowGenerationPlan.FixedKind && selected.Length == expected.Length && expected.All(row =>
                selected.Count(x => x.name == row.name && x.sha256 == row.sha256 &&
                    (ulong)new FileInfo(ShadowHash.SafeChild(plan.Root, x.path)).Length == row.dllSize) == 1),
                "DeliveryFixedOrdinary", "Fixed runtime images differ from the generation plan.");
        }

        internal static void CheckEnvelope(ulong ordinary, ulong closure, ulong supplemental)
        {
            ulong limit = MetadataCapacityProfile2.AggregateDllEnvelopeBytes;
            ShadowHash.Require(ordinary <= limit && closure <= limit - ordinary &&
                supplemental <= limit - ordinary - closure, "DeliveryByteEnvelope", "Combined DLL input budget exceeded.");
        }

        // Only exact post-link images can use Consistent mode. No source DLL or
        // supersets. Actual registration and final page allocation remain runtime work.
        static ulong AddMetadata(string[] names, ShadowGenerationOutputReceipt demand, LinkedPlayerReceipt player,
            string linked, List<FileEntry> files, string payload)
        {
            ulong bytes = 0;
            ShadowHash.Require(names.Length != 0 || (demand.aotTypes.Length == 0 && demand.aotMethods.Length == 0),
                "DeliverySupplementalMetadata", "Generic demand lacks a stripped provider.");
            foreach (string name in names)
            {
                var identity = MetadataProvider(name, demand.resolverCatalog, player.assemblies);
                string source = ShadowHash.SafeChild(Path.Combine(linked, ShadowLinkedPlayerEvidence.DirectoryName), identity.path);
                ulong size = (ulong)new FileInfo(source).Length;
                ShadowHash.Require(size > 0 && size <= MetadataCapacityProfile2.MaxDllBytes, "DeliveryMetadataSize", name);
                bytes = checked(bytes + size);
                Add(files, source, payload, "Metadata/" + name + ".bytes", identity.sha256);
            }
            return bytes;
        }

        internal static LinkedPlayerFile MetadataProvider(string name, GenerationImage[] catalog, LinkedPlayerFile[] linked)
        {
            ShadowHash.Require(name.EndsWith(".dll", StringComparison.Ordinal) && Path.GetFileName(name) == name &&
                !name.Contains(":") && !name.Contains("/") && !name.Contains("\\"), "DeliveryMetadataName", name);
            var images = catalog.Where(x => x.role == "StrippedAot" && x.name + ".dll" == name).ToArray();
            var players = linked.Where(x => x.name == AssemblyIdentityUtil.CanonicalName(Path.GetFileNameWithoutExtension(name))).ToArray();
            ShadowHash.Require(images.Length == 1 && players.Length == 1 &&
                players[0].path == "Assemblies/" + players[0].name + ".dll" && players[0].sha256 == images[0].sha256 &&
                string.Equals(players[0].mvid, images[0].mvid, StringComparison.OrdinalIgnoreCase),
                "DeliverySupplementalMetadata", "Missing or mismatched post-link provider " + name);
            return players[0];
        }

        static CatalogEntry[] Catalog(VerifiedShadowResourceBaseline input, HashSet<string> affected)
        {
            var receipt = input.Receipt;
            var path = Path.Combine(input.Root, "Bundles", "Bundles");
            ShadowHash.Require(receipt.bundleDirectory == "Bundles" && ShadowHash.File(path) == receipt.unityCatalogSha256,
                "DeliveryCatalog", "Unity manifest does not match resource receipt.");
            var bundle = AssetBundle.LoadFromFile(path);
            ShadowHash.Require(bundle != null, "DeliveryCatalog", path);
            try
            {
                var graph = bundle.LoadAsset<AssetBundleManifest>("AssetBundleManifest");
                var names = new HashSet<string>(receipt.bundles.Select(x => x.name), StringComparer.Ordinal);
                ShadowHash.Require(graph != null && names.Count == receipt.bundles.Length &&
                    names.SetEquals(graph.GetAllAssetBundles()), "DeliveryCatalog", path);
                return receipt.bundles.OrderBy(x => x.name, StringComparer.Ordinal).Select(x => {
                    ShadowWorkflow.Output(input.Root, x.name);
                    var edges = graph.GetDirectDependencies(x.name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                    ShadowHash.Require(edges.All(n => n != x.name && names.Contains(n)) &&
                        x.assets.All(a => a.StartsWith("Assets/", StringComparison.Ordinal) &&
                            !a.Contains("..") && !a.Contains(":") && !a.Contains("\\")), "DeliveryCatalog", x.name);
                    return new CatalogEntry { name = x.name, baselineSha256 = x.sha256, sha256 = x.sha256, assets = x.assets,
                        dependencies = edges, replaced = affected.Contains(x.name) };
                }).ToArray();
            }
            finally { bundle.Unload(true); }
        }

        internal static void RequireCompilerPath(ShadowResourceBaselineReceipt receipt)
        {
            ShadowHash.Require(receipt.compilerSnapshotPath == "CompilerInputs" && !receipt.compilerSnapshotIsPlayer,
                "DeliveryCompilerPath", "Resource and patch code must use the same compiler receipt.");
        }

        static string Resources(string analysis, string baselineRoot, BuildTarget target, string architecture,
            ShadowBaselineManifest baseline, ShadowPatchManifest patch, List<FileEntry> files, string payload,
            bool replaceAll, out CatalogEntry[] catalog, out ShadowResourceBaselineReceipt effective)
        {
            var previous = ShadowResourceBaseline.ReadAndVerify(Path.Combine(baselineRoot, "ResourceInputs"), target, architecture);
            var receipt = previous.Receipt;
            ShadowHash.Require(ShadowHash.File(Path.Combine(previous.Root, ShadowResourceBaseline.ReceiptName)) ==
                baseline.resourceBuildReceiptHash && receipt.resourceAbiHash == baseline.resourceAbiHash &&
                receipt.bundles.Length == baseline.bundles.Length && baseline.bundles.All(x =>
                    receipt.bundles.Count(y => x.name == y.name && x.sha256 == y.sha256) == 1), "DeliveryCatalog", patch.patchId);
            var affected = new HashSet<string>(patch.resourceBundlesRequired, StringComparer.Ordinal);
            effective = receipt;
            catalog = Catalog(previous, new HashSet<string>());
            if (patch.dllOnly)
            {
                ShadowHash.Require(affected.Count == 0 && patch.resourceAbiHash == baseline.resourceAbiHash &&
                    !Directory.Exists(Path.Combine(analysis, "ResourceTarget")), "DeliveryResources", patch.patchId);
                return baseline.resourceBuildReceiptHash;
            }
            var current = ShadowResourceBaseline.ReadAndVerify(Path.Combine(analysis, "ResourceTarget"), target, architecture);
            var replacement = current.Receipt;
            RequireCompilerPath(replacement);
            ShadowHash.Require(!replacement.compilerSnapshotIsPlayer && replacement.compilerSnapshotHash == patch.compileSnapshotHash &&
                replacement.resourceAbiHash == patch.resourceAbiHash && !current.Index.hasUnknown &&
                replacement.bundles.Length == receipt.bundles.Length && affected.IsSubsetOf(receipt.bundles.Select(x => x.name)),
                "DeliveryResources", "Expected complete snapshot-paired catalog and resource ABI.");
            effective = replacement;
            // An explicit full replacement ships the entire verified catalog. A
            // delta must still retain exact bytes, asset paths and dependencies.
            if (replaceAll) affected.UnionWith(receipt.bundles.Select(x => x.name));
            var next = Catalog(current, affected);
            foreach (var old in receipt.bundles)
            {
                var entry = replacement.bundles.Single(b => b.name == old.name);
                next.Single(x => x.name == old.name).baselineSha256 = old.sha256;
                if (!affected.Contains(entry.name))
                {
                    var prior = catalog.Single(x => x.name == old.name);
                    var updated = next.Single(x => x.name == old.name);
                    ShadowHash.Require(entry.sha256 == old.sha256 && prior.assets.SequenceEqual(updated.assets) &&
                        prior.dependencies.SequenceEqual(updated.dependencies), "DeliveryBundleDrift", old.name);
                    continue;
                }
                string name = Path.GetFileName(ShadowWorkflow.Output(payload, entry.name));
                Add(files, Path.Combine(current.Root, replacement.bundleDirectory, name), payload, "Bundles/" + name, entry.sha256);
            }
            catalog = next;
            return ShadowHash.File(Path.Combine(current.Root, ShadowResourceBaseline.ReceiptName));
        }
    }
}
