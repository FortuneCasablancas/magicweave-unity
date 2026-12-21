using System.IO;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.UnityLinker;
using UnityEditor.PackageManager;

namespace Magicweave.Editor
{
    /// <summary>
    /// Hands UnityLinker the package's <c>Runtime/link.xml</c>. Unity does not read a link.xml that sits
    /// inside a package, so without this the models would be stripped from a High-stripping build.
    /// </summary>
    /// <remarks>
    /// The folder is found from this assembly, because it differs between the embedded copy in the
    /// test project and the read-only copy in Library/PackageCache a studio gets.
    /// </remarks>
    public sealed class MagicweaveLinker : IUnityLinkerProcessor
    {
        /// <summary>Run before the other processors; the order does not matter to us.</summary>
        public int callbackOrder
        {
            get { return 0; }
        }

        /// <summary>The package-relative path of the file, kept apart so it is easy to see.</summary>
        internal const string LinkXml = "Runtime/link.xml";

        /// <inheritdoc />
        public string GenerateAdditionalLinkXmlFile(BuildReport report, UnityLinkerBuildPipelineData data)
        {
            var info = PackageInfo.FindForAssembly(typeof(MagicweaveLinker).Assembly);
            if (info == null)
                throw new BuildFailedException(
                    "Magicweave: cannot find the xyz.magicweave.sdk package folder, so its link.xml cannot be handed to the linker.");
            var path = Path.Combine(info.resolvedPath, LinkXml);
            if (!File.Exists(path))
                throw new BuildFailedException("Magicweave: " + path + " is missing; the package is incomplete.");
            return path;
        }
    }
}
