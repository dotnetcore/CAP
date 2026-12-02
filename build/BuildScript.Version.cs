using System;
using System.IO;
using System.Xml;
using FlubuCore.Context;

namespace BuildScript
{
    public partial class BuildScript
    {
        public BuildVersion FetchBuildVersion(ITaskContext context)
        {
            var content = File.ReadAllText(RootDirectory.CombineWith("build/version.props"));

            XmlDocument doc = new XmlDocument();
            doc.LoadXml(content);

            var versionMajor = doc.DocumentElement!.SelectSingleNode("/Project/PropertyGroup/VersionMajor")!.InnerText;
            var versionMinor = doc.DocumentElement.SelectSingleNode("/Project/PropertyGroup/VersionMinor")!.InnerText;
            var versionPatch = doc.DocumentElement.SelectSingleNode("/Project/PropertyGroup/VersionPatch")!.InnerText;
            var versionQuality = doc.DocumentElement.SelectSingleNode("/Project/PropertyGroup/VersionQuality")!.InnerText;
            versionQuality = string.IsNullOrWhiteSpace(versionQuality) ? null : versionQuality;

            var suffix = versionQuality;

            var isGitHubActions = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";
            var isCi = isGitHubActions || !context.BuildServers().IsLocalBuild;
            var isTagged = isGitHubActions &&
                Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "push" &&
                Environment.GetEnvironmentVariable("GITHUB_REF_TYPE") == "tag";

            if (!isTagged)
            {
                suffix += (isCi ? "preview-" : "dv-") + CreateStamp();
            }

            suffix = string.IsNullOrWhiteSpace(suffix) ? null : suffix;

            var version = new BuildVersion
            {
                Major = int.Parse(versionMajor),
                Minor = int.Parse(versionMinor),
                Patch = int.Parse(versionPatch),
                Quality = versionQuality,
                Suffix = suffix
            };

            if (isTagged)
            {
                var tag = Environment.GetEnvironmentVariable("GITHUB_REF_NAME");
                var expectedTag = $"v{version.Version()}";
                if (!string.Equals(tag, expectedTag, StringComparison.Ordinal))
                    throw new InvalidOperationException($"Release tag '{tag}' must match '{expectedTag}' from build/version.props.");
            }

            return version;
        }
    }
}
