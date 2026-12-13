using nadena.dev.ndmf.runtime;
using UnityEngine;

namespace ranhai613.NDMFExtensions
{
    internal static class AvatarRelativeReference
    {
        private const string AvatarRootPath = "$$$AVATAR_ROOT$$$";

        internal static string GetPath(Transform avatarRoot, Component target)
        {
            if (avatarRoot == null || target == null) return null;
            return target.transform == avatarRoot
                ? AvatarRootPath
                : RuntimeUtil.RelativePath(avatarRoot, target.transform);
        }

        internal static T Resolve<T>(Transform avatarRoot, T directReference, string path) where T : Component
        {
            if (directReference != null && (avatarRoot == null || directReference.transform.IsChildOf(avatarRoot)))
                return directReference;
            if (avatarRoot == null || string.IsNullOrEmpty(path)) return directReference;

            var target = path == AvatarRootPath ? avatarRoot : avatarRoot.Find(path);
            return target != null ? target.GetComponent<T>() : directReference;
        }
    }
}
