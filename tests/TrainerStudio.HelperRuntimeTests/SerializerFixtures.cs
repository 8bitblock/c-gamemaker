// Owned layout fixtures; live Unity plugin tests cover their actual runtime types.
namespace UnityEngine
{
    public struct Vector2 { public float x, y; }
    public struct Vector3 { public float x, y, z; }
    public struct Vector4 { public float x, y, z, w; }
    public struct Quaternion { public float x, y, z, w; }
}
namespace Microsoft.Xna.Framework
{
    public struct Vector2 { public float X, Y; }
}
