using System;
using System.Collections.Generic;
using UnityEngine;
using VRC.SDKBase;

namespace ranhai613.NDMFExtensions
{
    [Serializable]
    public struct BlendShapeAnimationBinding
    {
        public SkinnedMeshRenderer ReferenceMesh;
        [SerializeField, HideInInspector] internal string ReferenceMeshPath;
        public string Blendshape;
        [Tooltip("Transform pose at the start corresponds to blendshape weight 0, and the end to weight 100.")]
        public AnimationClip SyncClip;
    }

    [ExecuteInEditMode]
    [DisallowMultipleComponent]
    [AddComponentMenu("Ranhai's NDMF Extensions/RNE Blendshape Animation Sync")]
    public class RNEBlendshapeAnimationSync : MonoBehaviour, IEditorOnly
    {
        public List<BlendShapeAnimationBinding> Bindings = new List<BlendShapeAnimationBinding>();

        #if UNITY_EDITOR
        internal static event Action<Component> PreviewStateChanged;

        private void OnEnable() => PreviewStateChanged?.Invoke(this);

        private void OnDisable() => PreviewStateChanged?.Invoke(this);
        #endif

        internal void ResolveReferences(Transform avatarRoot)
        {
            for (var i = 0; i < Bindings.Count; i++)
            {
                var binding = Bindings[i];
                binding.ReferenceMesh = AvatarRelativeReference.Resolve(avatarRoot, binding.ReferenceMesh,
                    binding.ReferenceMeshPath);
                Bindings[i] = binding;
            }
        }
    }
}
