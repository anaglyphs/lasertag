using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

// Temporary: logs the first frame any transform or renderer bound turns NaN/Infinity during play.
[InitializeOnLoad]
static class NonFiniteTransformWatcher
{
	static readonly HashSet<Object> reported = new();

	static NonFiniteTransformWatcher() => RenderPipelineManager.beginContextRendering += (_, _) => Scan();

	static bool IsNonFinite(Vector3 v) => !(float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z));

	static string PathOf(Transform t)
	{
		string path = t.name;
		for (Transform p = t.parent; p != null; p = p.parent) path = p.name + "/" + path;
		return path;
	}

	static void Report(Object owner, Transform t, string what)
	{
		if (!reported.Add(owner)) return;
		Debug.LogError($"[NonFinite] frame {Time.frameCount} {what}: {PathOf(t)}", owner);
	}

	static void Scan()
	{
		if (!EditorApplication.isPlaying) { reported.Clear(); return; }

		foreach (Transform t in Object.FindObjectsByType<Transform>(FindObjectsInactive.Exclude))
			if (IsNonFinite(t.position) || IsNonFinite(t.lossyScale))
				Report(t, t, $"transform pos={t.position} scale={t.lossyScale}");

		foreach (Renderer r in Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude))
			if (r.enabled && (IsNonFinite(r.bounds.center) || IsNonFinite(r.bounds.extents)))
				Report(r, r.transform, $"{r.GetType().Name} bounds={r.bounds}");
	}
}
