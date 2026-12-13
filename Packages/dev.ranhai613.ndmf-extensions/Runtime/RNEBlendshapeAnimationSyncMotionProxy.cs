#nullable enable

using nadena.dev.ndmf.animator;
using UnityEngine;
using VRC.SDKBase;

namespace ranhai613.NDMFExtensions
{
    [AddComponentMenu("")]
    public class RNEBlendshapeAnimationSyncMotionProxy : MonoBehaviour, IEditorOnly, IVirtualizeMotion
    {
        [HideInInspector]
        public AnimationClip SourceClip;

        [HideInInspector]
        public Motion CurrentMotion;

        Motion? IVirtualizeMotion.Motion
        {
            get => CurrentMotion != null ? CurrentMotion : SourceClip;
            set => CurrentMotion = value;
        }

        string IVirtualizeMotion.GetMotionBasePath(object ndmfBuildContext, bool clearPath)
        {
            return "";
        }
    }
}
