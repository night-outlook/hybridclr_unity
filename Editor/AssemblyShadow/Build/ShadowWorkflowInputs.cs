using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HybridCLR.Editor.Installer;
using UnityEngine;

namespace HybridCLR.Editor.AssemblyShadow
{
    internal static class ShadowWorkflowInputs
    {
        // Unity also owns the project lock. Serialize reentrant menu/CLI operations in this project.
        internal static FileStream Acquire()
        {
            string path = Path.GetFullPath("Library/AssemblyShadow.workflow.lock");
            ShadowWorkflow.RejectLinks(path);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        static IEnumerable<string> Files(string directory)
        {
            ShadowWorkflow.RejectLinks(directory);
            foreach (var path in Directory.GetFileSystemEntries(directory))
            {
                var flags = File.GetAttributes(path);
                ShadowHash.Require((flags & FileAttributes.ReparsePoint) == 0, "WorkflowLink", path);
                if ((flags & FileAttributes.Directory) == 0) yield return path;
                else foreach (var child in Files(path)) yield return child;
            }
        }

        internal static string Tree(string directory)
        {
            var root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var entries = Files(root).Select(file => {
                string name = file.Substring(root.Length).Replace(Path.DirectorySeparatorChar, '/');
                ShadowHash.Require(name.IndexOfAny(new[] { '\r', '\n', '\\', ':' }) < 0 && names.Add(name.Normalize()),
                    "WorkflowAmbiguousPath", name);
                return ShadowHash.File(file) + " " + name;
            });
            return ShadowHash.Text(string.Join("\n", entries.OrderBy(x => x, StringComparer.Ordinal)));
        }

        internal static string Sources()
        {
            return ShadowHash.Text(Tree("Assets") + Tree("Packages") + Tree("ProjectSettings") +
                PinnedSourceInstaller.VerifyWorkflowInstallation() + ShadowPlayerWorkflow.GenerationHash());
        }
    }
}
