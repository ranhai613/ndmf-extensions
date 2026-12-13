using System;
using UnityEngine;
using VRC.SDKBase;

namespace ranhai613.NDMFExtensions
{
    [DisallowMultipleComponent]
    [AddComponentMenu("Ranhai's NDMF Extensions/RNE Skinned Mesh Constraint")]
    public class RNESkinnedMeshConstraint : MonoBehaviour, IEditorOnly
    {
        public enum BindingMethod
        {
            ClosestFace,
            ClosestVertex
        }

        public enum ConstraintMode
        {
            SurfaceOrientation,
            BakedBlendShapeRotation
        }

        [Tooltip("The skinned mesh to follow.")]
        public SkinnedMeshRenderer SourceMesh;
        [SerializeField, HideInInspector] internal string SourceMeshPath;

        public BindingMethod BindMethod = BindingMethod.ClosestFace;

        [Tooltip("Surface Orientation follows the deformed triangle. Baked Blend Shape Rotation uses one Parent Constraint and approximates the rotation.")]
        public ConstraintMode Mode = ConstraintMode.BakedBlendShapeRotation;


        [Tooltip("Position used to find the nearest point. Defaults to this object's transform.")]
        public Transform SampleTarget;
        [SerializeField, HideInInspector] internal string SampleTargetPath;
        [SerializeField, HideInInspector] internal SkinnedMeshSurfaceBinding BakedBinding;
        internal bool FollowsBlendshapeOnly => this is RNESkinnedMeshBlendshapeConstraint;
        internal bool FollowsBonesOnly => this is RNESkinnedMeshBoneConstraint;

        #if UNITY_EDITOR
        internal static event Action<Component> PreviewStateChanged;

        protected void OnEnable() => PreviewStateChanged?.Invoke(this);

        protected void OnDisable() => PreviewStateChanged?.Invoke(this);
        #endif

        internal void ResolveReferences(Transform avatarRoot)
        {
            SourceMesh = AvatarRelativeReference.Resolve(avatarRoot, SourceMesh, SourceMeshPath);
            SampleTarget = AvatarRelativeReference.Resolve(avatarRoot, SampleTarget, SampleTargetPath);
        }
    }
}
