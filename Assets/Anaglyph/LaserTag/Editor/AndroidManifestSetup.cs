using System.IO;
using System.Xml.Linq;
using UnityEditor.Android;

namespace Anaglyph.LaserTag.Editor
{
	/// <summary>Supplies the Android network policy and Quest OS compatibility declaration.</summary>
	public sealed class AndroidManifestSetup : IPostGenerateGradleAndroidProject
	{
		private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";
		private static readonly XNamespace Horizon = "http://schemas.horizonos/sdk";

		public int callbackOrder => 10000;

		public void OnPostGenerateGradleAndroidProject(string unityLibraryPath)
		{
			string main = Path.Combine(unityLibraryPath, "src", "main");
			string resources = Path.Combine(main, "res", "xml");
			Directory.CreateDirectory(resources);
			File.WriteAllText(Path.Combine(resources, "network_sec_config.xml"),
				"<network-security-config><base-config cleartextTrafficPermitted=\"false\"/></network-security-config>");

			string path = Path.Combine(main, "AndroidManifest.xml");
			XDocument manifest = XDocument.Load(path);
			XElement root = manifest.Root;
			foreach (XElement feature in root.Elements("uses-feature"))
			{
				if ((string)feature.Attribute(Android + "name") != "com.oculus.feature.PASSTHROUGH") continue;

				// Unity can strip custom namespace prefixes when it processes the source manifest.
				root.SetAttributeValue(XNamespace.Xmlns + "horizonos", Horizon.NamespaceName);
				root.SetElementValue(Horizon + "uses-horizonos-sdk", null);
				root.Add(new XElement(Horizon + "uses-horizonos-sdk",
					new XAttribute(Horizon + "minSdkVersion", 68),
					new XAttribute(Horizon + "targetSdkVersion", 74)));
				manifest.Save(path);
				break;
			}
		}
	}
}
