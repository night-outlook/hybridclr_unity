using System.IO;
using System.Reflection;
using NUnit.Framework;

namespace HybridCLR.Editor.AssemblyShadow.Tests
{
    public class ShadowWorkflowTests
    {
        static object Invoke(string method, params object[] args)
        {
            var owner = method == "Tree" ? typeof(ShadowDelivery).Assembly.GetType(
                "HybridCLR.Editor.AssemblyShadow.ShadowWorkflowInputs", true) : typeof(ShadowDelivery);
            try { return owner.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, args); }
            catch (TargetInvocationException e) when (e.InnerException is ShadowBuildException)
            {
                throw e.InnerException;
            }
        }

        [TestCase(true, "A.pdb", true)]
        [TestCase(false, "A.pdb", false)]
        [TestCase(true, null, false)]
        [TestCase(false, "", false)]
        public void OnlyAvailableAnalysisSymbolsAreOptional(bool enabled, string path, bool expected)
        {
            var method = typeof(ShadowPatchManifestBuilder).GetMethod("IncludeSymbols", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.AreEqual(expected, method.Invoke(null, new object[] { enabled, path }));
        }

        static string H(char c) => new string(c, 64);
        static ShadowRepositoryPin Pin(char c) => new ShadowRepositoryPin { url = "project", revision = new string(c, 40) };
        static ShadowSourcePins Pins(char editor) => new ShadowSourcePins {
            unityVersion = "2022.3.62f2", target = "StandaloneOSX", architecture = "arm64",
            hybridclr = Pin('a'), il2cppPlus = Pin('b'), hybridclrUnity = Pin(editor), demo = Pin('d')
        };

        static ShadowWorkflowIdentity Make(char editor, char api = '1', char bridge = '2', char inventory = '3')
        {
            var p = Pins('c');
            var b = new ShadowBaselineManifest {
                unityVersion = p.unityVersion, target = p.target, architecture = p.architecture,
                sourcePins = p, runtimeAbiHash = p.RuntimeAbiHash(), nativeLibrarySha256 = H('a'), playerBuildGuid = "player",
                nativeBudgetCapabilityVersion = MetadataCapacityProfile2.BudgetCapabilityVersion,
                metadataCapacityReport2 = new MetadataCapacityProfile2PreliminaryReport {
                    nativeSourceRevision = p.hybridclr.revision, nativeCodecHeaderSha256 = H('b'),
                    fitsPreliminary = true, runtimeFinalizationRequired = true
                },
                metadataEncodingProfile2 = new MetadataEncodingProfile2 {
                    nativeSourceRevision = p.hybridclr.revision, nativeCodecHeaderSha256 = H('b')
                }
            };
            return ShadowWorkflowIdentity.Create(b, Pins(editor), H(api), H(bridge), H(inventory), H('4'), H('5'), H('6'), H('7'));
        }

        [TestCase("M2N", "alternate", "same", 1)]
        [TestCase("N2M", "installed", "changed", 1)]
        [TestCase("ReversePInvoke", "installed", "same", 3)]
        [TestCase("Struct", "alternate", "same", 1)]
        public void CoverageRequiresInstalledKeyAbiAndSlots(string kind, string key, string abi, int capacity)
        {
            var available = new[] { new GenerationAbiEntry { key = "installed", abi = "same", capacity = 2 } };
            var wanted = new[] { new GenerationAbiEntry { key = key, abi = abi, capacity = capacity } };
            var assemblies = new[] { "Demand" };
            Invoke("RequireKeys", available, available, kind, assemblies);
            Assert.Throws<ShadowBuildException>(() => Invoke("RequireKeys", available, wanted, kind, assemblies));
        }

        [Test]
        public void FullCatalogNeedsExplicitStructuralMode()
        {
            string root = Path.GetFullPath("Library/M08Catalog-" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "ResourceTarget"));
            try
            {
                var method = typeof(ShadowWorkflow).GetMethod("ResourceTree", BindingFlags.NonPublic | BindingFlags.Static);
                Assert.AreNotEqual(method.Invoke(null, new object[] { root, false, true }),
                    method.Invoke(null, new object[] { root, false, false }));
                Assert.IsInstanceOf<ShadowBuildException>(Assert.Throws<TargetInvocationException>(() =>
                    method.Invoke(null, new object[] { root, true, true })).InnerException);
            }
            finally { Directory.Delete(root, true); }
        }

        [Test]
        public void MetadataMustMatchStrippedPlayerImage()
        {
            var catalog = new[] { new GenerationImage { name = "System.Core", role = "StrippedAot", sha256 = H('1'), mvid = "a" } };
            var linked = new[] { new LinkedPlayerFile { name = "system.core", path = "Assemblies/system.core.dll", sha256 = H('1'), mvid = "a" } };
            Assert.AreSame(linked[0], Invoke("MetadataProvider", "System.Core.dll", catalog, linked));
            Assert.Throws<ShadowBuildException>(() => Invoke("MetadataProvider", "System.Core.dll", catalog, new LinkedPlayerFile[0]));
            linked[0].sha256 = H('2');
            Assert.Throws<ShadowBuildException>(() => Invoke("MetadataProvider", "System.Core.dll", catalog, linked));
            linked[0].sha256 = H('1');
            catalog[0].role = "Compiler";
            Assert.Throws<ShadowBuildException>(() => Invoke("MetadataProvider", "System.Core.dll", catalog, linked));
        }

        [Test]
        public void SupplementalEnvelopeIncludesOrdinaryAndClosure()
        {
            var max = MetadataCapacityProfile2.AggregateDllEnvelopeBytes;
            Invoke("CheckEnvelope", 1UL, 2UL, max - 3);
            Assert.Throws<ShadowBuildException>(() => Invoke("CheckEnvelope", 1UL, 2UL, max - 2));
            Assert.Throws<ShadowBuildException>(() => Invoke("CheckEnvelope", ulong.MaxValue, 1UL, 1UL));
        }

        [Test]
        public void RejectIndependentResourceCompilerReceipt()
        {
            var receipt = new ShadowResourceBaselineReceipt();
            Invoke("RequireCompilerPath", receipt);
            receipt.compilerSnapshotPath = "SecondSnapshot";
            Assert.Throws<ShadowBuildException>(() => Invoke("RequireCompilerPath", receipt));
            receipt.compilerSnapshotPath = "CompilerInputs";
            receipt.compilerSnapshotIsPlayer = true;
            Assert.Throws<ShadowBuildException>(() => Invoke("RequireCompilerPath", receipt));
        }

        [TestCase("missing")]
        [TestCase("substituted")]
        [TestCase("extra")]
        [TestCase("marker")]
        [TestCase("same-editor")]
        public void RejectIncompleteOrSubstitutedCandidate(string scenario)
        {
            string root = Path.GetFullPath("Library/test-" + System.Guid.NewGuid().ToString("N"));
            string payload = Path.Combine(root, "Content");
            Directory.CreateDirectory(payload);
            try
            {
                string path = Path.Combine(payload, "deployment.json");
                File.WriteAllText(path, "{}");
                string file = Path.Combine(payload, "A1.dll");
                File.WriteAllText(file, "v1");
                File.WriteAllText(Path.Combine(root, "candidate.json"),
                    "{\"scope\":\"UnsignedDevelopmentOnly\",\"preparedBy\":42,\"manifestSha256\":\"" +
                    ShadowHash.File(path) + "\",\"contentSha256\":\"" + Invoke("Tree", payload) + "\"}");
                Invoke("CheckCandidate", root, root, 43);
                int pid = 43;
                if (scenario == "missing") File.Delete(file);
                if (scenario == "substituted") File.WriteAllText(file, "v2");
                if (scenario == "extra") File.WriteAllText(file + ".bak", "x");
                if (scenario == "marker") File.WriteAllText(Path.Combine(root, "development-ready.json"), "{}");
                if (scenario == "same-editor") pid = 42;
                Assert.Throws<ShadowBuildException>(() => Invoke("CheckCandidate", root, root, pid));
            }
            finally { Directory.Delete(root, true); }
        }

        [Test]
        public void ToolingChangeIsDirectionalAndCannotSelfApprove()
        {
            var before = Make('c');
            var after = Make('e');
            Assert.AreEqual(before.runtimeContractId, after.runtimeContractId);
            Assert.AreEqual(before.nativeCapabilityInventoryId, after.nativeCapabilityInventoryId);
            Assert.AreNotEqual(before.toolchainProvenanceId, after.toolchainProvenanceId);
            Assert.AreNotEqual(before.buildEvidenceId, after.buildEvidenceId);
            Assert.Throws<ShadowBuildException>(() => ShadowSourcePins.RequireCompatible(Pins('c'), Pins('e')));
            Assert.AreNotEqual(ShadowWorkflowIdentity.Transition(before, after), ShadowWorkflowIdentity.Transition(after, before));
            Assert.Throws<ShadowBuildException>(() => ShadowWorkflowIdentity.RequireSameToolchain(before, after));
            ShadowWorkflowIdentity.RequireSameToolchain(before, Make('c'));
            foreach (var changed in new[] { Make('e', api:'a'), Make('e', bridge:'b'), Make('e', inventory:'c') })
                Assert.Throws<ShadowBuildException>(() => ShadowWorkflowIdentity.Transition(before, changed));
        }

        [TestCase("..")]
        [TestCase("/tmp")]
        [TestCase("a/b")]
        [TestCase("a\\b")]
        [TestCase("CON.txt")]
        [TestCase("file.")]
        [TestCase("C:drive")]
        public void InvalidOutput(string name)
        {
            Assert.Throws<ShadowBuildException>(() => ShadowWorkflow.Output("Library", name));
        }

        [Test]
        public void ValidOutput()
        {
            Assert.AreEqual(Path.GetFullPath("Library/patch-1.2"), ShadowWorkflow.Output("Library", "patch-1.2"));
        }
    }
}
