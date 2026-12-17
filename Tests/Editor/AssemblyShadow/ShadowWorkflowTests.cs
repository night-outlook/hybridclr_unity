using System.IO;
using NUnit.Framework;

namespace HybridCLR.Editor.AssemblyShadow.Tests
{
    public class ShadowWorkflowTests
    {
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
