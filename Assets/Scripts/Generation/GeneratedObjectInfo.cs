// GeneratedObjectInfo.cs
// Put on every AI-generated object (GenerationClient adds it to the template; the spawner's copies keep it),
// so during Play you can tell which prompt message made an object: select it and look at the Inspector.
// The message id is also in the object names: Gen_<message id>_<block>_<label> (template) and
// Block_<cell>_<block>_<message id> (the copies on the cells), and in the file names: <message id>_<block>.glb / .fbx (server and Assets/Generated/Runs/).

using UnityEngine;

[DisallowMultipleComponent]
public class GeneratedObjectInfo : MonoBehaviour
{
    [Tooltip("Id of the prompt message that made this object, e.g. p1208-213405 (p + month day - hour minute second). " +
             "Objects made later for newly placed block types in the same style get <id>-1, <id>-2 ...")]
    public string messageId;
    public string prompt;
    [Tooltip("Block type (firmware id), e.g. R6k8")]
    public string blockId;
    public string label;
    public string mode;
    [Tooltip("File the object was loaded from, on the generation server")]
    public string file;
    [Tooltip("Where the .glb / .fbx was saved in this project (Assets/Generated/Runs/<prompt + layout>/...). " +
             "Empty when it was loaded directly (built player, Save In Project off) or for .json shape objects")]
    public string assetPath;
}
