using System;
using System.Collections.Generic;
using UnityEngine;

namespace ranhai613.NDMFExtensions
{
    [Serializable]
    internal sealed class SkinnedMeshSurfaceBinding
    {
        public bool IsBaked;
        public Vector2 UV;
        public Vector3 RestPosition;
        public Vector3 RestNormal;
        public Vector3 PositionOffset;
        public Quaternion RotationOffset;

        internal static bool TryResolve(Mesh mesh, SkinnedMeshSurfaceBinding binding, out SurfacePoint point)
        {
            point = default;
            if (mesh == null || binding?.IsBaked != true) return false;

            var vertices = mesh.vertices;
            var uv = mesh.uv;
            if (uv.Length != vertices.Length) return false;

            // Tolerances are relative to the undeformed mesh size so they do not depend on the avatar's scale.
            var size = Mathf.Max(mesh.bounds.size.magnitude, 0.0001f);
            var maxDistance = size * 0.06f;
            var bestScore = float.PositiveInfinity;
            var bestPosition = Vector3.zero;
            var bestNormal = Vector3.zero;
            var candidates = new List<(SurfacePoint point, Vector3 position, Vector3 normal, float score)>();
            var indices = new List<int>();
            for (var submesh = 0; submesh < mesh.subMeshCount; submesh++)
            {
                if (mesh.GetTopology(submesh) != MeshTopology.Triangles) continue;
                mesh.GetTriangles(indices, submesh);
                for (var i = 0; i < indices.Count; i += 3)
                {
                    var a = indices[i];
                    var b = indices[i + 1];
                    var c = indices[i + 2];
                    var ab = uv[b] - uv[a];
                    var ac = uv[c] - uv[a];
                    var determinant = Cross(ab, ac);
                    if (Mathf.Abs(determinant) <= 1e-12f) continue;
                    var delta = binding.UV - uv[a];
                    var v = Cross(delta, ac) / determinant;
                    var w = Cross(ab, delta) / determinant;
                    var weights = new Vector3(1f - v - w, v, w);
                    const float tolerance = 0.0001f;
                    if (weights.x < -tolerance || weights.y < -tolerance || weights.z < -tolerance) continue;
                    weights = Vector3.Max(Vector3.zero, weights);
                    weights /= weights.x + weights.y + weights.z;

                    var candidate = new SurfacePoint(a, b, c, weights, ab, ac);
                    var position = candidate.Position(vertices[a], vertices[b], vertices[c]);
                    if (!SurfacePoint.TryNormal(vertices[b] - vertices[a], vertices[c] - vertices[a],
                        out var normal)) continue;
                    var alignment = Vector3.Dot(normal, binding.RestNormal);
                    var distance = Vector3.Distance(position, binding.RestPosition);
                    if (alignment < 0.5f || distance > maxDistance) continue;

                    var score = distance / size + (1f - alignment) * 0.04f;
                    candidates.Add((candidate, position, normal, score));
                    if (score >= bestScore) continue;
                    bestScore = score;
                    bestPosition = position;
                    bestNormal = normal;
                    point = candidate;
                }
            }

            if (float.IsPositiveInfinity(bestScore)) return false;
            foreach (var candidate in candidates)
            {
                if (candidate.score > bestScore + 0.002f) continue;
                // Adjacent triangles at a UV edge can represent the same surface point.
                if (point.SharesSupport(candidate.point) &&
                    (candidate.position - bestPosition).sqrMagnitude <= size * size * 1e-10f &&
                    Vector3.Dot(candidate.normal, bestNormal) >= 0.98f) continue;
                point = default;
                return false;
            }
            return true;
        }

        internal static float Cross(Vector2 a, Vector2 b) => a.x * b.y - a.y * b.x;
    }

    internal readonly struct SurfacePoint
    {
        internal readonly int A;
        internal readonly int B;
        internal readonly int C;
        internal readonly Vector3 Weights;
        private readonly Vector2 _uvAB;
        private readonly Vector2 _uvAC;

        internal SurfacePoint(int a, int b, int c, Vector3 weights, Vector2 uvAB, Vector2 uvAC)
        {
            (A, B, C, Weights, _uvAB, _uvAC) = (a, b, c, weights, uvAB, uvAC);
        }

        internal Vector3 Position(Vector3 a, Vector3 b, Vector3 c) => a * Weights.x + b * Weights.y + c * Weights.z;

        internal static bool TryNormal(Vector3 ab, Vector3 ac, out Vector3 normal)
        {
            var cross = Vector3.Cross(ab, ac);
            var areaSquared = cross.sqrMagnitude;
            if (areaSquared <= 1e-12f * ab.sqrMagnitude * ac.sqrMagnitude)
            {
                normal = default;
                return false;
            }

            // Vector3.normalized treats valid normals of small triangles as zero.
            normal = cross / Mathf.Sqrt(areaSquared);
            return true;
        }

        internal bool SharesSupport(SurfacePoint other)
        {
            return Contains(other.A, other.Weights.x) && Contains(other.B, other.Weights.y) &&
                Contains(other.C, other.Weights.z);
        }

        private bool Contains(int index, float weight)
        {
            if (weight <= 0.0001f) return true;
            var support = (index == A ? Weights.x : 0f) + (index == B ? Weights.y : 0f) +
                (index == C ? Weights.z : 0f);
            return Mathf.Abs(support - weight) <= 0.0001f;
        }

        internal bool TryFrame(Vector3 a, Vector3 b, Vector3 c, out Quaternion rotation)
        {
            var ab = b - a;
            var ac = c - a;
            var determinant = SkinnedMeshSurfaceBinding.Cross(_uvAB, _uvAC);
            if (!TryNormal(ab, ac, out var normal) || Mathf.Abs(determinant) <= 1e-12f)
            {
                rotation = Quaternion.identity;
                return false;
            }

            // U gives a consistent orientation even when the replacement mesh triangulates the UV island differently.
            var tangent = (_uvAC.y * ab - _uvAB.y * ac) / determinant;
            rotation = Quaternion.LookRotation(normal, Vector3.Cross(normal, tangent / tangent.magnitude));
            return true;
        }

        internal bool TryPose(Vector3 a, Vector3 b, Vector3 c, Transform avatarRoot,
            SkinnedMeshSurfaceBinding binding, out Pose pose)
        {
            a = avatarRoot.InverseTransformPoint(a);
            b = avatarRoot.InverseTransformPoint(b);
            c = avatarRoot.InverseTransformPoint(c);
            if (!TryFrame(a, b, c, out var frame))
            {
                pose = default;
                return false;
            }

            pose = new Pose(avatarRoot.TransformPoint(Position(a, b, c) + frame * binding.PositionOffset),
                avatarRoot.rotation * frame * binding.RotationOffset);
            return true;
        }
    }
}
