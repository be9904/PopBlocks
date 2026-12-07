// GlbObjectLoader.cs
// Loads .glb meshes (TRELLIS output, or the .glb copies of shape programs) at runtime with glTFast,
// and fits them onto one board cell.
//
// glTFast is optional: install it with Package Manager > + > Add package by name >
// "com.unity.cloud.gltfast". This script finds it by reflection, so the project compiles with or
// without it and nothing else has to be set up. Without glTFast, IsAvailable is false and only the
// shape-program objects (built by GenShapeBuilder) can be shown.
// Device builds (IL2CPP): if GLB objects stay empty in a build but work in the Editor, add a link.xml
// with <assembly fullname="glTFast" preserve="all"/> (see docs/PIPELINE.md).

using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

public static class GlbObjectLoader
{
    static Type importType;
    static bool searched;

    /// <summary>True when the glTFast package is installed.</summary>
    public static bool IsAvailable { get { return ImportType != null; } }

    static Type ImportType
    {
        get
        {
            if (!searched)
            {
                searched = true;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var t = asm.GetType("GLTFast.GltfImport", false);
                    if (t != null) { importType = t; break; }
                }
            }
            return importType;
        }
    }

    /// <summary>
    /// Coroutine: load GLB bytes and instantiate the glTF scene under <paramref name="parent"/>.
    /// Calls done(root, null) on success or done(null, error) on failure.
    /// </summary>
    public static IEnumerator Load(byte[] data, string uri, Transform parent, Action<GameObject, string> done)
    {
        if (!IsAvailable)
        {
            done(null, "glTFast is not installed (Package Manager: com.unity.cloud.gltfast)");
            yield break;
        }
        object importer = null;
        string error = null;
        Task loadTask = null;
        try
        {
            importer = CreateImporter();
            loadTask = CallAsync(importer, new[] { "LoadGltfBinary", "Load" }, typeof(byte[]), data, uri);
            if (loadTask == null) error = "this glTFast version has no LoadGltfBinary(byte[]) / Load(byte[])";
        }
        catch (Exception e) { error = "glTFast load call failed: " + Inner(e).Message; }
        if (error != null) { Dispose(importer); done(null, error); yield break; }
        while (!loadTask.IsCompleted) yield return null;
        if (!TaskOk(loadTask, out error)) { Dispose(importer); done(null, "GLB could not be read: " + error); yield break; }

        var root = new GameObject("glb");
        root.transform.SetParent(parent, false);
        Task instTask = null;
        try
        {
            instTask = CallAsync(importer, new[] { "InstantiateMainSceneAsync" }, typeof(Transform), root.transform, null);
            if (instTask == null)
            {   // older glTFast: synchronous InstantiateMainScene(Transform)
                var m = importer.GetType().GetMethods().FirstOrDefault(x => x.Name == "InstantiateMainScene" &&
                    x.GetParameters().Length >= 1 && x.GetParameters()[0].ParameterType == typeof(Transform));
                if (m == null) error = "no InstantiateMainScene method found";
                else if (!(bool)m.Invoke(importer, Args(m, root.transform, null))) error = "instantiation failed";
            }
        }
        catch (Exception e) { error = "glTFast instantiate failed: " + Inner(e).Message; }
        if (instTask != null)
        {
            while (!instTask.IsCompleted) yield return null;
            TaskOk(instTask, out error);
        }
        if (error != null)
        {
            UnityEngine.Object.Destroy(root);
            Dispose(importer);
            done(null, error);
            yield break;
        }
        // keep the importer alive while the object exists: it owns the meshes, materials and textures
        root.AddComponent<GltfImportHolder>().importer = importer;
        done(root, null);
    }

    static object CreateImporter()
    {
        var ctor = ImportType.GetConstructors().OrderBy(c => c.GetParameters().Length).First();
        var ps = ctor.GetParameters();
        var args = new object[ps.Length];
        for (int i = 0; i < ps.Length; i++) args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
        return ctor.Invoke(args);
    }

    /// <summary>Call the first public method with one of the names whose first parameter is firstType.</summary>
    static Task CallAsync(object target, string[] names, Type firstType, object first, string uri)
    {
        foreach (string name in names)
        {
            var m = target.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(x => x.Name == name && typeof(Task).IsAssignableFrom(x.ReturnType))
                .Where(x => x.GetParameters().Length >= 1 && x.GetParameters()[0].ParameterType == firstType)
                .OrderBy(x => x.GetParameters().Length).FirstOrDefault();
            if (m != null) return (Task)m.Invoke(target, Args(m, first, uri));
        }
        return null;
    }

    static object[] Args(MethodInfo m, object first, string uri)
    {
        var ps = m.GetParameters();
        var args = new object[ps.Length];
        args[0] = first;
        for (int i = 1; i < ps.Length; i++)
        {
            if (ps[i].ParameterType == typeof(Uri)) args[i] = string.IsNullOrEmpty(uri) ? null : new Uri(uri);
            else if (ps[i].ParameterType == typeof(CancellationToken)) args[i] = CancellationToken.None;
            else args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;
        }
        return args;
    }

    static bool TaskOk(Task task, out string error)
    {
        error = null;
        if (task.IsFaulted) { error = Inner(task.Exception).Message; return false; }
        if (task.IsCanceled) { error = "cancelled"; return false; }
        var prop = task.GetType().GetProperty("Result");
        if (prop != null && prop.PropertyType == typeof(bool) && !(bool)prop.GetValue(task)) { error = "glTFast returned false"; return false; }
        return true;
    }

    static Exception Inner(Exception e)
    {
        while (e.InnerException != null) e = e.InnerException;
        return e;
    }

    static void Dispose(object importer)
    {
        var d = importer as IDisposable;
        if (d != null) d.Dispose();
    }

    // ------------------------------------------------------------ fitting onto a cell

    /// <summary>
    /// Wrap a loaded model in a pivot object (footprint centre on the floor) and scale it so it fits a
    /// footprint x footprint cell (times fill) and maxHeight. yawDegrees turns the model first:
    /// glTF assets face +Z, our objects should face -Z (towards the person), hence the default 180.
    /// </summary>
    public static GameObject WrapAndFit(GameObject model, string name, Transform parent, float footprint,
                                        float maxHeight, float fill, float yawDegrees, float targetHeight = 0f)
    {
        var pivot = new GameObject(name);
        pivot.transform.SetParent(parent, false);
        model.transform.SetParent(pivot.transform, false);
        model.transform.localPosition = Vector3.zero;
        model.transform.localRotation = Quaternion.Euler(0f, yawDegrees, 0f);
        model.transform.localScale = Vector3.one;
        Bounds b;
        if (!LocalMeshBounds(pivot.transform, out b)) return pivot;
        float scale;
        Vector3 offset;
        ComputeFitToHeight(b, footprint, targetHeight, maxHeight, fill, out scale, out offset);
        model.transform.localScale = Vector3.one * scale;
        model.transform.localPosition = offset;
        return pivot;
    }

    /// <summary>Uniform scale and offset that put bounds b on the floor, centred, inside the cell.</summary>
    public static void ComputeFit(Bounds b, float footprint, float maxHeight, float fill, out float scale, out Vector3 offset)
    {
        ComputeFitToHeight(b, footprint, 0f, maxHeight, fill, out scale, out offset);
    }

    /// <summary>
    /// Like ComputeFit, but aims for a real height (targetHeight, metres; 0 = as tall as maxHeight allows).
    /// The footprint (footprint * fill on X and Z) always wins, so a wide object on a small cell ends up lower.
    /// </summary>
    public static void ComputeFitToHeight(Bounds b, float footprint, float targetHeight, float maxHeight, float fill,
                                          out float scale, out Vector3 offset)
    {
        float limit = float.MaxValue;
        if (b.size.x > 1e-6f) limit = Math.Min(limit, footprint * fill / b.size.x);
        if (b.size.z > 1e-6f) limit = Math.Min(limit, footprint * fill / b.size.z);
        if (b.size.y > 1e-6f)
        {
            float h = targetHeight > 0f ? Math.Min(targetHeight, maxHeight) : maxHeight;
            limit = Math.Min(limit, h / b.size.y);
        }
        scale = limit == float.MaxValue ? 1f : limit;
        offset = new Vector3(-b.center.x * scale, -b.min.y * scale, -b.center.z * scale);
    }

    /// <summary>Bounds of all meshes under root, in root's local space. Works on inactive objects too.</summary>
    public static bool LocalMeshBounds(Transform root, out Bounds result)
    {
        result = new Bounds();
        bool any = false;
        Matrix4x4 toRoot = root.worldToLocalMatrix;
        foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
            Encapsulate(ref result, ref any, mf.sharedMesh, toRoot * mf.transform.localToWorldMatrix);
        foreach (var sk in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            Encapsulate(ref result, ref any, sk.sharedMesh, toRoot * sk.transform.localToWorldMatrix);
        return any;
    }

    static void Encapsulate(ref Bounds result, ref bool any, Mesh mesh, Matrix4x4 m)
    {
        if (mesh == null) return;
        Bounds mb = mesh.bounds;
        Vector3 c = mb.center, e = mb.extents;
        for (int i = 0; i < 8; i++)
        {
            var corner = new Vector3(c.x + ((i & 1) == 0 ? -e.x : e.x), c.y + ((i & 2) == 0 ? -e.y : e.y),
                                     c.z + ((i & 4) == 0 ? -e.z : e.z));
            Vector3 p = m.MultiplyPoint3x4(corner);
            if (!any) { result = new Bounds(p, Vector3.zero); any = true; }
            else result.Encapsulate(p);
        }
    }
}
