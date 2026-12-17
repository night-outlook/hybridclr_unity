using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Linq;
using System.Text;

namespace HybridCLR.Editor.AssemblyShadow
{
    // Selected development profile only: thin little-endian arm64 Mach-O with retained symbols
    // and directly readable table pointers. Other linker representations require separate proof.
    internal sealed class ShadowLinkedBridge
    {
        sealed class Section
        {
            public string name;
            public ulong start, size;
            public uint offset;
            public bool Contains(ulong address, ulong length)
            {
                return address >= start && length <= size && address - start <= size - length;
            }
        }

        readonly byte[] image;
        readonly string source;
        readonly Dictionary<string, ulong> functions = new Dictionary<string, ulong>(StringComparer.Ordinal);
        static readonly Regex Wrapper = new Regex(@"^__ZL?(\d+)(__M2N[F]?_|__N2M_|__ReversePInvokeMethod_)", RegexOptions.CultureInvariant);
        static readonly Regex Row = new Regex("^\\s*\\{\"([^\"]+)\",\\s*(?:\\(Il2CppMethodPointer\\))?\"?([^\"}]+)\"?\\},", RegexOptions.Multiline);

        readonly List<Section> sections = new List<Section>();
        readonly Dictionary<string, ulong> symbols = new Dictionary<string, ulong>(StringComparer.Ordinal);
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        static void Check(bool ok, string detail)
        {
            ShadowHash.Require(ok, "WorkflowNativeTable", detail);
        }

        uint U32(int i) { return BitConverter.ToUInt32(image, i); }
        ulong U64(int i) { return BitConverter.ToUInt64(image, i); }

        string Text(int pos, int limit)
        {
            Check(pos >= 0 && limit <= image.Length && pos < limit, "Invalid string bounds");
            int end = Array.IndexOf(image, (byte)0, pos, limit - pos);
            Check(end >= pos, "Unterminated string");
            return Utf8.GetString(image, pos, end - pos);
        }

        ShadowLinkedBridge(byte[] library, string source)
        {
            image = library;
            this.source = source;
            Check(BitConverter.IsLittleEndian && image.Length >= 32 && U32(0) == 0xfeedfacf &&
                U32(4) == 0x100000c && U32(12) == 6, "Expected arm64 Mach-O dylib");
            checked
            {
                int sym = 0, pos = 32, end = 32 + (int)U32(20);
                Check(end <= image.Length, "Load command bounds");
                for (uint n = 0; n < U32(16); ++n)
                {
                    int size = (int)U32(pos + 4);
                    Check(size >= 8 && pos + size <= end, "Load command size");
                    if (U32(pos) == 0x19)
                    {
                        Check(size >= 72 && 72 + 80 * U32(pos + 64) == size, "Section count");
                        for (int p = pos + 72; p < pos + size; p += 80)
                            sections.Add(new Section { name = Encoding.ASCII.GetString(image, p + 16, 16).TrimEnd('\0') + "/" +
                                Encoding.ASCII.GetString(image, p, 16).TrimEnd('\0'),
                                start = U64(p + 32), size = U64(p + 40), offset = U32(p + 48) });
                    }
                    if (U32(pos) == 2)
                    {
                        Check(sym == 0 && size == 24, "Symbol command");
                        sym = pos;
                    }
                    pos += size;
                }
                Check(pos == end && sym != 0, "Missing symbol table");
                int table = (int)U32(sym + 8), strings = (int)U32(sym + 16), limit = strings + (int)U32(sym + 20);
                Check(limit <= image.Length && table + U32(sym + 12) * 16 <= image.Length, "Symbol bounds");
                for (uint i = 0; i < U32(sym + 12); i++)
                {
                    int entry = table + (int)i * 16;
                    if ((image[entry + 4] & 0xee) != 0x0e) continue;
                    int at = strings + (int)U32(entry);
                    if (at + 2 >= limit || image[at] != 95 || (image[at + 1] != 95 && image[at + 1] != 103)) continue;
                    string name = Text(at, limit);
                    var match = Wrapper.Match(name);
                    if (match.Success)
                    {
                        int length = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                        string key = name.Substring(match.Groups[2].Index, length);
                        functions.Add(key, U64(entry + 8));
                        continue;
                    }
                    if (name != "_g_AssemblyShadowInventory" && !name.StartsWith("__ZN9hybridclr11interpreter", StringComparison.Ordinal)) continue;
                    ulong address = U64(entry + 8);
                    int section = image[entry + 5] - 1;
                    Check(section >= 0 && section < sections.Count && sections[section].Contains(address, 1), name);
                    symbols.Add(name, address);
                }
            }
        }

        int Offset(ulong address, int length, params string[] allowed)
        {
            var section = sections.Single(s => allowed.Contains(s.name) && s.Contains(address, (ulong)length));
            int pos = checked((int)(section.offset + (address - section.start)));
            Check(pos <= image.Length - length, section.name);
            return pos;
        }

        string CString(ulong address)
        {
            int p = Offset(address, 1, "__TEXT/__cstring");
            string value = Text(p, image.Length);
            Offset(address, Utf8.GetByteCount(value) + 1, "__TEXT/__cstring");
            return value;
        }

        void VerifyTable(string name, GenerationAbiEntry[] entries, bool mapping = false)
        {
            string suffix = "g_" + name + "E";
            ulong address = symbols.Single(x => x.Key.EndsWith(suffix, StringComparison.Ordinal)).Value;
            var expected = entries.ToDictionary(x => x.key, x => x.capacity, StringComparer.Ordinal);
            int count = expected.Values.Sum();
            string declaration = "hybridclr::interpreter::g_" + name + "[]";
            int from = source.IndexOf(declaration, StringComparison.Ordinal);
            Check(from >= 0 && from == source.LastIndexOf(declaration, StringComparison.Ordinal), name);
            int end = source.IndexOf("};", from, StringComparison.Ordinal);
            var rows = Row.Matches(source.Substring(from, end - from));
            Check(rows.Count == count, name + " source count");
            string last = null;
            var groups = new HashSet<string>(StringComparer.Ordinal);
            int start = Offset(address, checked(16 * (count + 1)), "__DATA_CONST/__const", "__TEXT/__const");
            for (int i = 0; i < count; ++i)
            {
                int pos = start + 16 * i;
                string key = CString(U64(pos));
                Check(expected.ContainsKey(key) && --expected[key] >= 0, name + " " + key);
                ulong target = U64(pos + 8);
                Check(rows[i].Groups[1].Value == key, name + " source key");
                string value = rows[i].Groups[2].Value;
                if (mapping) Check(CString(target) == value, key);
                else
                {
                    Offset(target, 4, "__TEXT/__text");
                    if (name == "reversePInvokeMethodStub")
                    {
                        if (last != key) Check(groups.Add(key), "Non-contiguous callback group " + key);
                        last = key;
                        Check(value == "__ReversePInvokeMethod_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), value);
                    }
                    Check(functions.TryGetValue(value, out var symbol) && symbol == target, name + " " + value);
                }
            }
            Check(U64(start + count * 16) == 0 && U64(start + count * 16 + 8) == 0, name + " terminator");
        }

        internal static void Verify(byte[] bytes, ShadowGenerationOutput bridge)
        {
            string file = ShadowHash.SafeChild(Path.GetDirectoryName(bridge.ReceiptPath), bridge.OutputPath);
            var content = File.ReadAllBytes(file);
            Check(ShadowHash.Bytes(content) == bridge.OutputSha256, file);
            var reader = new ShadowLinkedBridge(bytes, Utf8.GetString(content));
            string marker = ShadowWorkflowGeneration.Marker(bridge);
            int offset = reader.Offset(reader.symbols["_g_AssemblyShadowInventory"], marker.Length + 1, "__TEXT/__const");
            Check(reader.Text(offset, offset + marker.Length + 1) == marker, "Inventory marker");
            var receipt = bridge.Receipt;
            reader.VerifyTable("managed2nativeStub", receipt.managedToNative);
            reader.VerifyTable("native2managedStub", receipt.nativeToManaged);
            reader.VerifyTable("adjustThunkStub", receipt.adjustThunks);
            reader.VerifyTable("fullName2SignatureStub", receipt.structMappings, true);
            reader.VerifyTable("reversePInvokeMethodStub", receipt.reversePInvoke);
            reader.VerifyTable("managed2NativeFunctionPointerCallStub", receipt.calli);
        }
    }
}
