using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Compilation;

// Adds Unity's analyzers and source generators to generated .csproj files when the
// Visual Studio project generator omits them (any external editor other than Visual Studio).
public class CSProjectAnalyzerInjector : AssetPostprocessor
{
	private static string OnGeneratedCSProject(string projectPath, string projectXml)
	{
		if (projectXml.Contains("<Analyzer "))
			return projectXml;

		string assemblyName = Path.GetFileNameWithoutExtension(projectPath);
		Assembly assembly = CompilationPipeline.GetAssemblies(AssembliesType.Editor)
			.FirstOrDefault(candidate => candidate.name == assemblyName);
		if (assembly == null || assembly.compilerOptions.RoslynAnalyzerDllPaths.Length == 0)
			return projectXml;

		StringBuilder analyzerItems = new StringBuilder("  <ItemGroup>\n");
		foreach (string analyzerPath in assembly.compilerOptions.RoslynAnalyzerDllPaths)
			analyzerItems.Append($"    <Analyzer Include=\"{Path.GetFullPath(analyzerPath)}\" />\n");
		analyzerItems.Append("  </ItemGroup>\n");

		int projectEnd = projectXml.LastIndexOf("</Project>");
		return projectEnd < 0 ? projectXml : projectXml.Insert(projectEnd, analyzerItems.ToString());
	}
}
