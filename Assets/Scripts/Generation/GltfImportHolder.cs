// GltfImportHolder.cs
// Added by GlbObjectLoader to a loaded GLB object. Unity needs this MonoBehaviour in its own file.

using System;
using UnityEngine;

/// <summary>Keeps a glTFast importer alive while its object exists and disposes it afterwards.</summary>
public class GltfImportHolder : MonoBehaviour
{
    public object importer;

    void OnDestroy()
    {
        var d = importer as IDisposable;
        if (d != null) d.Dispose();
        importer = null;
    }
}
