using System;
using System.IO;
using System.Text.RegularExpressions;
using HybridCLR.Editor.Installer;

namespace HybridCLR.Editor.AssemblyShadow
{
    // The sole allowed tooling delta is this reviewed Settings label correction.
    // Compare entire Git trees and both blobs. Do not trust the caller's change classification.
    internal static class ShadowWorkflowCompatibility
    {
        const string Provider = "Editor/AssemblyShadow/Settings/AssemblyShadowSettingsProvider.cs";
        // Exact Git blob IDs, including encoding and final line endings.
        const string Old = "d407ab551681870b99cab72b8cd4d6e33a997aa7";
        const string New = "0ccb0be0ba9e19f6dbf59f776fbc30b434e61f64";

        internal static void RequireSources(ShadowSourcePins baseline, ShadowSourcePins current)
        {
            if (baseline.hybridclrUnity.revision == current.hybridclrUnity.revision)
            {
                ShadowSourcePins.RequireCompatible(baseline, current);
                return;
            }
            string before = baseline.hybridclrUnity.revision;
            string after = current.hybridclrUnity.revision;
            ShadowHash.Require(baseline.schemaVersion == 1 && current.schemaVersion == 1 &&
                baseline.unityVersion == current.unityVersion && baseline.target == current.target &&
                baseline.architecture == current.architecture && baseline.hybridclr.url == current.hybridclr.url &&
                baseline.hybridclr.revision == current.hybridclr.revision &&
                baseline.il2cppPlus.url == current.il2cppPlus.url && baseline.il2cppPlus.revision == current.il2cppPlus.revision &&
                baseline.hybridclrUnity.url == current.hybridclrUnity.url &&
                Regex.IsMatch(before ?? "", @"\A[0-9a-f]{40}\z") && Regex.IsMatch(after ?? "", @"\A[0-9a-f]{40}\z"),
                "WorkflowTransition", "Target, native or source identity changed.");
            ShadowHash.Require(Git("rev-parse", "HEAD") == after &&
                Git("status", "--porcelain=v1", "--untracked-files=all") == "" &&
                Git("diff-tree", "-r", "--no-renames", "--no-ext-diff", "--no-commit-id", "--name-only",
                    "--ignore-submodules=none", before, after, "--") == Provider &&
                Git("ls-tree", before, "--", Provider) == "100644 blob " + Old + "\t" + Provider &&
                Git("ls-tree", after, "--", Provider) == "100644 blob " + New + "\t" + Provider &&
                Git("hash-object", "--no-filters", "--", Provider) == New,
                "WorkflowTransition", "Expected the exact approved settings label correction.");
        }

        static string Git(params string[] arguments)
        {
            var args = new string[arguments.Length + 1];
            args[0] = "--no-replace-objects";
            Array.Copy(arguments, 0, args, 1, arguments.Length);
            var result = BashUtil.RunCommand2(SettingsUtil.PackageRootPath, "git", args, false);
            if (result.ExitCode != 0) throw new InvalidDataException("Cannot prove the Editor transition.");
            return result.StdOut.TrimEnd('\r', '\n');
        }
    }
}
