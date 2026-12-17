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
        const string Old = "Draw(\"patchOutputRoot\", \"Patch output root\");";
        const string New = "Draw(\"patchOutputRoot\", \"Patch analysis output root (not deployable)\");";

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
                Git("diff", "--no-renames", "--no-ext-diff", "--name-only", before, after, "--") == Provider &&
                Git("ls-tree", before, "--", Provider).StartsWith("100644 blob ", StringComparison.Ordinal) &&
                Git("ls-tree", after, "--", Provider).StartsWith("100644 blob ", StringComparison.Ordinal),
                "WorkflowTransition", "Not an isolated provider label change.");
            string previous = Git("show", before + ":" + Provider);
            string next = Git("show", after + ":" + Provider);
            ShadowHash.Require(previous.IndexOf(Old, StringComparison.Ordinal) >= 0 &&
                previous.IndexOf(Old, StringComparison.Ordinal) == previous.LastIndexOf(Old, StringComparison.Ordinal) &&
                previous.Replace(Old, New) == next, "WorkflowTransition", "Provider contents differ from the approved change.");
        }

        static string Git(params string[] arguments)
        {
            var result = BashUtil.RunCommand2(SettingsUtil.PackageRootPath, "git", arguments, false);
            if (result.ExitCode != 0) throw new InvalidDataException("Cannot prove the Editor transition.");
            return result.StdOut.TrimEnd('\r', '\n');
        }
    }
}
