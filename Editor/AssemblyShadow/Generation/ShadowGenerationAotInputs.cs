using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using dnlib.DotNet;
using HybridCLR.Editor.Meta;

namespace HybridCLR.Editor.AssemblyShadow
{
    [Serializable]
    public sealed class ShadowGenerationAotReceipt
    {
        public int schemaVersion = 1;
        public string kind = "GeneratorStripInputs";
        public string planHash, target, architecture, sourceDirectory, inventoryHash;
        public string[] excludedSelectedNames;
        public GenerationImage[] images;
    }

    public sealed class VerifiedGenerationAotInputs
    {
        private readonly ShadowGenerationAotReceipt receipt;
        public string Root { get; private set; }
        public string InventoryHash { get { return receipt.inventoryHash; } }
        public ShadowGenerationAotReceipt Receipt { get { return GenerationIO.Clone(receipt); } }
        public IReadOnlyList<string> RootNames
        { get { return Array.AsReadOnly(receipt.images.Where(image => !receipt.excludedSelectedNames.Contains(AssemblyIdentityUtil.CanonicalName(image.name))).Select(image => image.name).ToArray()); } }
        internal VerifiedGenerationAotInputs(string root, ShadowGenerationAotReceipt receipt)
        { Root = Path.GetFullPath(root); this.receipt = GenerationIO.Clone(receipt); }
        public void VerifyUnchanged(VerifiedGenerationPlan plan)
        { ShadowGenerationAotInputs.ReadAndVerify(Root, plan, InventoryHash); }
        public GenerationAssemblyResolver CreateResolver(VerifiedGenerationPlan plan)
        {
            plan.VerifyUnchanged(); VerifyUnchanged(plan);
            var files = plan.Receipt.catalog.ToDictionary(image => AssemblyIdentityUtil.CanonicalName(image.name), image => new GenerationAssemblyResolver.Input(plan.Root, image));
            foreach (var image in receipt.images.Where(image => !receipt.excludedSelectedNames.Contains(AssemblyIdentityUtil.CanonicalName(image.name))))
                files[AssemblyIdentityUtil.CanonicalName(image.name)] = new GenerationAssemblyResolver.Input(Root, image);
            return new GenerationAssemblyResolver(files.Values);
        }
    }

    public static class ShadowGenerationAotInputs
    {
        public const string ReceiptName = "generation-aot-inputs.json";
        public static VerifiedGenerationAotInputs Capture(string outputRoot, VerifiedGenerationPlan plan, string strippedAotDirectory,
            IEnumerable<string> explicitExcludedSelectedNames)
        {
            plan.VerifyUnchanged(); GenerationIO.NewRoot(outputRoot);
            var images = new List<GenerationImage>();
            foreach (string path in Directory.GetFiles(strippedAotDirectory, "*.dll", SearchOption.TopDirectoryOnly).OrderBy(path => path, StringComparer.Ordinal))
            {
                string name;
                using (var module = ModuleDefMD.Load(File.ReadAllBytes(path))) name = module.Assembly.Name.String;
                ShadowHash.Require(!images.Any(image => string.Equals(image.name, name, StringComparison.OrdinalIgnoreCase)), "GenerationCollision", name);
                string relative = "Assemblies/" + name + ".dll"; Directory.CreateDirectory(Path.Combine(outputRoot, "Assemblies"));
                File.Copy(path, ShadowHash.SafeChild(outputRoot, relative));
                string pdb = Path.ChangeExtension(path, ".pdb"), pdbRelative = null;
                if (File.Exists(pdb)) { pdbRelative = "Assemblies/" + name + ".pdb"; File.Copy(pdb, ShadowHash.SafeChild(outputRoot, pdbRelative)); }
                images.Add(GenerationIO.Image(outputRoot, relative, pdbRelative, Path.GetFullPath(path), "StrippedAot"));
            }
            var receipt = new ShadowGenerationAotReceipt { planHash = plan.PlanHash, target = plan.Target, architecture = plan.Architecture,
                sourceDirectory = Path.GetFullPath(strippedAotDirectory), images = images.ToArray(),
                excludedSelectedNames = (explicitExcludedSelectedNames ?? new string[0]).Select(AssemblyIdentityUtil.CanonicalName).OrderBy(name => name, StringComparer.Ordinal).ToArray() };
            receipt.inventoryHash = ComputeHash(receipt); GenerationIO.Write(Path.Combine(outputRoot, ReceiptName), receipt);
            return ReadAndVerify(outputRoot, plan, receipt.inventoryHash);
        }
        public static VerifiedGenerationAotInputs ReadAndVerify(string root, VerifiedGenerationPlan plan, string expectedHash = null)
        {
            plan.VerifyUnchanged(); var receipt = GenerationIO.Read<ShadowGenerationAotReceipt>(Path.Combine(root, ReceiptName));
            ShadowHash.Require(receipt.schemaVersion == 1 && receipt.kind == "GeneratorStripInputs" && receipt.planHash == plan.PlanHash &&
                receipt.target == plan.Target && receipt.architecture == plan.Architecture && receipt.inventoryHash == ComputeHash(receipt) &&
                (expectedHash == null || receipt.inventoryHash == expectedHash), "GenerationAotReceipt", root);
            GenerationIO.VerifyImages(root, receipt.images);
            ShadowHash.Require(receipt.images.Length > 0 && receipt.excludedSelectedNames != null, "GenerationAotEmpty", root);
            RequireExclusions(receipt.images, plan.SelectedNames, receipt.excludedSelectedNames);
            foreach (var image in receipt.images)
                ShadowHash.Require(image.path == "Assemblies/" + image.name + ".dll" && image.role == "StrippedAot", "GenerationAotReceipt", image.name);
            var expected = new HashSet<string>(receipt.images.Select(image => Path.GetFullPath(ShadowHash.SafeChild(root, image.path))), StringComparer.Ordinal);
            ShadowHash.Require(expected.SetEquals(Directory.GetFiles(root, "*.dll", SearchOption.AllDirectories).Select(Path.GetFullPath)), "GenerationCatalog", root);
            return new VerifiedGenerationAotInputs(root, receipt);
        }
        internal static void RequireExclusions(GenerationImage[] images, IEnumerable<string> selectedNames, string[] excludedNames)
        {
            string[] collisions = images.Select(image => AssemblyIdentityUtil.CanonicalName(image.name))
                .Intersect(selectedNames.Select(AssemblyIdentityUtil.CanonicalName)).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            ShadowHash.Require(excludedNames != null && collisions.SequenceEqual(excludedNames), "GenerationCollision",
                "Explicit exclusions must equal the exact selected/stripped collision set.");
        }
        public static string ComputeHash(ShadowGenerationAotReceipt receipt)
        { var copy = GenerationIO.Clone(receipt); copy.inventoryHash = null; return ShadowHash.Text("assembly-shadow-generation-aot:1\n" + Convert.ToBase64String(GenerationIO.Bytes(copy))); }
    }

    // Both the legacy path resolver and subsequent dnlib type resolution stay
    // inside the same byte-bound catalog. Missing optional netstandard lookups
    // throw too, preventing AssemblyCacheBase's ambient fallback branch.
    public sealed class GenerationAssemblyResolver : HybridCLR.Editor.Meta.IAssemblyResolver, IDisposable
    {
        internal sealed class Input
        {
            internal string root;
            internal GenerationImage image;
            internal Input(string root, GenerationImage image) { this.root = root; this.image = GenerationIO.Clone(image); }
        }
        private readonly Dictionary<string, Input> inputs;
        private readonly List<ModuleDefMD> resolutionModules = new List<ModuleDefMD>();
        internal GenerationAssemblyResolver(string root, IEnumerable<GenerationImage> images) : this(images.Select(image => new Input(root, image))) { }
        internal GenerationAssemblyResolver(IEnumerable<Input> values)
        { inputs = values.ToDictionary(input => AssemblyIdentityUtil.CanonicalName(input.image.name), StringComparer.Ordinal); }
        public string ResolveAssembly(string assemblyName, bool throwExIfNotFind)
        {
            Input input;
            ShadowHash.Require(inputs.TryGetValue(AssemblyIdentityUtil.CanonicalName(assemblyName), out input), "GenerationResolutionMissing", assemblyName);
            GenerationIO.VerifyImages(input.root, new[] { input.image });
            return ShadowHash.SafeChild(input.root, input.image.path);
        }
        public IReadOnlyList<GenerationImage> Catalog
        { get { return Array.AsReadOnly(inputs.Values.Select(input => GenerationIO.Clone(input.image)).OrderBy(image => image.name, StringComparer.Ordinal).ToArray()); } }
        public void Bind(AssemblyCacheBase cache)
        {
            var resolver = new ExactResolver(); var context = cache.ModCtx;
            context.AssemblyResolver = resolver; context.Resolver = new Resolver(resolver) { ProjectWinMDRefs = false };
            foreach (Input input in inputs.Values)
            {
                ModuleDefMD module;
                if (!cache.LoadedModules.TryGetValue(input.image.name, out module))
                { module = ModuleDefMD.Load(File.ReadAllBytes(ResolveAssembly(input.image.name, true)), context); resolutionModules.Add(module); }
                resolver.Add(module, input.image.assemblyIdentity);
            }
        }
        // Deployment may only use a physical definition from its declared assembly,
        // or the exact implementation selected by the captured runtime facade.
        internal string[] PhysicalProviders(IEnumerable<GenericClass> types, IEnumerable<GenericMethod> methods,
            byte[] runtimeFacade)
        {
            var modules = new Dictionary<string, ModuleDefMD>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            using (var facade = ModuleDefMD.Load(runtimeFacade))
            try
            {
                ShadowHash.Require(facade.Assembly.FullName == NativeLayoutIdentityContext.NetstandardIdentity,
                    "GenerationFacade", facade.Assembly.FullName);
                foreach (var input in inputs.Values.Where(x => x.image.role == "StrippedAot"))
                {
                    var module = ModuleDefMD.Load(File.ReadAllBytes(ResolveAssembly(input.image.name, true)));
                    modules.Add(module.Assembly.FullName, module);
                }
                foreach (var type in types)
                    names.Add(PhysicalDefinition(type.Type, null, facade, modules));
                foreach (var method in methods)
                    names.Add(PhysicalDefinition(method.Method.DeclaringType, method.Method, facade, modules));
                return names.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            }
            finally { foreach (var module in modules.Values) module.Dispose(); }
        }

        static string Owner(ITypeDefOrRef type, ModuleDef facade)
        {
            string identity = type.DefinitionAssembly.FullName;
            if (identity != NativeLayoutIdentityContext.NetstandardIdentity) return identity;
            var forwards = facade.ExportedTypes.Where(x => x.FullName == type.FullName &&
                x.IsForwarder && x.Implementation is AssemblyRef).ToArray();
            ShadowHash.Require(forwards.Length == 1, "GenerationProviderForward", type.FullName);
            return forwards[0].DefinitionAssembly.FullName;
        }

        internal static string PhysicalDefinition(TypeDef type, MethodDef method, ModuleDef facade,
            IDictionary<string, ModuleDefMD> modules)
        {
            string identity = Owner(type, facade);
            ShadowHash.Require(modules.TryGetValue(identity, out var module),
                "GenerationProviderOwner", type.FullName + " from " + identity);
            var matches = module.GetTypes().Where(t => t.FullName == type.FullName).ToArray();
            ShadowHash.Require(matches.Length == 1 && matches[0].GenericParameters.Count == type.GenericParameters.Count &&
                matches[0].IsValueType == type.IsValueType && matches[0].IsInterface == type.IsInterface,
                "GenerationProviderType", type.FullName);
            if (method != null)
            {
                string shape = PhysicalSignature(method.MethodSig, facade);
                ShadowHash.Require(method.DeclaringType == type && matches[0].Methods.Count(candidate =>
                    candidate.Name == method.Name && candidate.IsStatic == method.IsStatic &&
                    candidate.GenericParameters.Count == method.GenericParameters.Count &&
                    PhysicalSignature(candidate.MethodSig, facade) == shape) == 1,
                    "GenerationProviderMethod", method.FullName);
            }
            return module.Name.String;
        }

        static string PhysicalSignature(MethodSig signature, ModuleDef facade)
        {
            var writer = new CanonicalSignatureWriter();
            writer.Token(signature.CallingConvention.ToString());
            writer.Token(signature.GenParamCount.ToString());
            PhysicalType(signature.RetType, facade, writer);
            foreach (var type in signature.Params) PhysicalType(type, facade, writer);
            writer.Token("sentinel");
            foreach (var type in signature.ParamsAfterSentinel ?? new List<TypeSig>()) PhysicalType(type, facade, writer);
            return writer.ToString();
        }

        static void PhysicalType(TypeSig type, ModuleDef facade, CanonicalSignatureWriter writer)
        {
            ShadowHash.Require(type != null && !(type is FnPtrSig) && !(type is ModifierSig) && !(type is ArraySig),
                "GenerationProviderSignature", "Unsupported generic provider signature.");
            writer.Token(type.ElementType.ToString());
            if (type is GenericSig parameter) writer.Token(parameter.Number.ToString());
            else if (type is TypeDefOrRefSig direct)
            {
                writer.Token(direct.TypeDefOrRef.FullName);
                writer.Token(Owner(direct.TypeDefOrRef, facade));
            }
            else if (type is GenericInstSig instance)
            {
                PhysicalType(instance.GenericType, facade, writer);
                writer.Token(instance.GenericArguments.Count.ToString());
                foreach (var argument in instance.GenericArguments) PhysicalType(argument, facade, writer);
            }
            else
            {
                ShadowHash.Require(type.Next != null && (type is SZArraySig || type is ByRefSig || type is PtrSig),
                    "GenerationProviderSignature", type.FullName);
                PhysicalType(type.Next, facade, writer);
            }
        }

        internal string[] ResolveStrippedImplementationAssemblyNames(IEnumerable<string> definitionTypeNames)
        {
            var modules = inputs.Values.Where(input => input.image.role == "StrippedAot")
                .OrderBy(input => input.image.name, StringComparer.Ordinal)
                .Select(input => Tuple.Create(input, ModuleDefMD.Load(File.ReadAllBytes(ResolveAssembly(input.image.name, true))))).ToArray();
            try
            {
                var result = new HashSet<string>(StringComparer.Ordinal);
                foreach (string fullName in (definitionTypeNames ?? new string[0]).Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal))
                {
                    ShadowHash.Require(!string.IsNullOrWhiteSpace(fullName), "GenerationAotProvider", "A collected generic definition type name is empty.");
                    var matches = modules.Where(item => item.Item2.Find(fullName, false) != null).ToArray();
                    ShadowHash.Require(matches.Length == 1, "GenerationAotProvider",
                        fullName + " must have exactly one physical stripped-AOT provider; found " + matches.Length + ".");
                    result.Add(matches[0].Item2.Name.String);
                }
                return result.OrderBy(name => name, StringComparer.Ordinal).ToArray();
            }
            finally { foreach (var item in modules) item.Item2.Dispose(); }
        }
        private sealed class ExactResolver : dnlib.DotNet.IAssemblyResolver
        {
            private readonly Dictionary<string, AssemblyDef> assemblies = new Dictionary<string, AssemblyDef>(StringComparer.Ordinal);
            internal void Add(ModuleDefMD module, string identity)
            { ShadowHash.Require(module.Assembly.FullName == identity && !assemblies.ContainsKey(identity), "GenerationIdentity", identity); assemblies.Add(identity, module.Assembly); }
            public AssemblyDef Resolve(IAssembly assembly, ModuleDef sourceModule)
            {
                AssemblyDef found;
                ShadowHash.Require(assembly != null && assemblies.TryGetValue(assembly.FullName, out found), "GenerationResolutionMissing", assembly == null ? "null" : assembly.FullName);
                return assemblies[assembly.FullName];
            }
        }
        public void Dispose() { foreach (var module in resolutionModules) module.Dispose(); resolutionModules.Clear(); }
    }
}
