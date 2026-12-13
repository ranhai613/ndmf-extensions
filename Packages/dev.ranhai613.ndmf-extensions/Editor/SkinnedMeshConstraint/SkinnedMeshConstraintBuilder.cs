using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using Object = UnityEngine.Object;

namespace ranhai613.NDMFExtensions
{
    internal static class SkinnedMeshConstraintBuilder
    {
        internal static void Build(BuildContext context, AnimatorServicesContext animator,
            RNESkinnedMeshConstraint[] components,
            Action<SkinnedMeshRenderer, int, EditorCurveBinding, AnimationCurve> addCurve,
            List<Action> initializeConstraints)
        {
            if (components.Length == 0) return;

            var avatarRoot = context.AvatarRootTransform;
            var physBones = avatarRoot.GetComponentsInChildren<VRCPhysBone>(true)
                .ToLookup(physBone => physBone.rootTransform != null ? physBone.rootTransform : physBone.transform);
            var constraints = avatarRoot.GetComponentsInChildren<VRCConstraintBase>(true)
                .ToLookup(constraint => constraint.TargetTransform != null
                    ? constraint.TargetTransform
                    : constraint.transform);
            var bindings = new List<Binding>();

            // Sample every binding before installing constraints, so the bind pose is independent of build order.
            foreach (var component in components)
            {
                var renderer = component.SourceMesh;
                var baked = component.BakedBinding?.IsBaked == true;
                var sampleTarget = component.SampleTarget;
                if (sampleTarget == null && string.IsNullOrEmpty(component.SampleTargetPath))
                    sampleTarget = component.transform;
                if (renderer == null || renderer.sharedMesh == null ||
                    !renderer.transform.IsChildOf(avatarRoot) || (!baked &&
                    (sampleTarget == null || !sampleTarget.IsChildOf(avatarRoot))))
                {
                    Warn(component, "Assign a skinned mesh and sample target within this avatar.");
                    continue;
                }

                if (constraints[component.transform].Any() ||
                    component.TryGetComponent<UnityEngine.Animations.IConstraint>(out _))
                {
                    Warn(component, "The destination already has a constraint.");
                    continue;
                }

                var binding = Sample(component, renderer, baked ? default : sampleTarget.position, avatarRoot,
                    baked ? component.BakedBinding : null);
                if (binding != null) bindings.Add(binding);
            }

            var plannedSources = bindings.ToDictionary(binding => binding.Destination,
                binding => binding.Vertices.SelectMany(vertex => vertex.Influences).Select(influence => influence.Bone).Distinct());
            var directRestPoses = new List<(Transform destination, Pose rest)>();
            for (var index = 0; index < bindings.Count; index++)
            {
                var binding = bindings[index];
                var visited = new HashSet<Transform>();
                if (plannedSources[binding.Destination].Any(bone =>
                    DependsOn(bone, binding.Destination, constraints, plannedSources, visited)))
                {
                    Warn(binding.Destination, "The sampled bones would create a constraint cycle.");
                    continue;
                }
                var component = binding.Destination.GetComponent<RNESkinnedMeshConstraint>();
                if (component.FollowsBlendshapeOnly)
                {
                    if (binding.Destination == avatarRoot)
                    {
                        Warn(component, "Skinned Mesh Blendshape Constraint needs a destination below the avatar root.");
                        continue;
                    }
                    var motion = CreateBlendshapeMotion(binding, avatarRoot);
                    directRestPoses.Add((binding.Destination, motion.Rest));
                    ExcludeFromPhysBones(binding.Destination, avatarRoot, physBones);
                    var path = animator.ObjectPathRemapper.GetVirtualPathForObject(binding.Destination.gameObject);
                    foreach (var (shape, curves) in motion.Curves)
                    foreach (var (property, curve) in curves)
                        addCurve(binding.Renderer, shape, EditorCurveBinding.FloatCurve(path, typeof(Transform), property), curve);
                }
                else if (!component.FollowsBonesOnly &&
                    component.Mode == RNESkinnedMeshConstraint.ConstraintMode.BakedBlendShapeRotation)
                    CreateBakedConstraint(avatarRoot, animator, physBones, binding, index, addCurve, initializeConstraints);
                else
                    CreateConstraints(avatarRoot, animator, physBones, binding, index, addCurve, initializeConstraints,
                        component.FollowsBonesOnly);
                Object.DestroyImmediate(component);
            }

            // Capture every motion in the original pose before a direct attachment can move another binding.
            foreach (var (destination, rest) in directRestPoses)
                destination.SetLocalPositionAndRotation(rest.position, rest.rotation);
        }

        internal sealed class BlendshapeMotion
        {
            internal readonly Pose Rest;
            internal readonly Dictionary<int, List<(string property, AnimationCurve curve)>> Curves = new();

            internal BlendshapeMotion(Pose rest) => Rest = rest;
        }

        internal static BlendshapeMotion CreatePreviewBlendshapeMotion(RNESkinnedMeshConstraint component,
            SkinnedMeshRenderer renderer, Transform avatarRoot)
        {
            if (component.transform == avatarRoot) return null;
            var binding = Sample(component, renderer, default, avatarRoot, component.BakedBinding);
            return binding == null ? null : CreateBlendshapeMotion(binding, avatarRoot);
        }

        private static BlendshapeMotion CreateBlendshapeMotion(Binding binding, Transform avatarRoot)
        {
            var destination = binding.Destination;
            var avatarToParent = destination.parent.worldToLocalMatrix * avatarRoot.localToWorldMatrix;
            var avatarToParentRotation = Quaternion.Inverse(destination.parent.rotation) * avatarRoot.rotation;
            var mesh = binding.Renderer.sharedMesh;
            var vertices = binding.Vertices;
            var vertexIndices = vertices.Select(vertex => vertex.Index).ToArray();
            var weights = binding.Barycentric;
            if (vertices.Length == 1 || binding.VertexSlot >= 0)
            {
                weights = Vector3.zero;
                weights[Mathf.Max(0, binding.VertexSlot)] = 1f;
            }

            // Freeze skinning in the build pose. Each vertex can use several bones, while the
            // animated destination follows its own parent after the build.
            var skin = vertices.Select(vertex =>
            {
                var total = vertex.Influences.Sum(influence => influence.Weight);
                return vertex.Influences.Select(influence =>
                    (matrix: avatarRoot.worldToLocalMatrix * influence.Bone.localToWorldMatrix * influence.BindPose,
                        weight: influence.Weight / total)).ToArray();
            }).ToArray();
            var restPoints = vertices.Select((vertex, slot) => skin[slot].Aggregate(Vector3.zero,
                (point, influence) => point + influence.matrix.MultiplyPoint3x4(vertex.BindPoint) * influence.weight)).ToArray();
            var restFrame = GetFrame(restPoints, Quaternion.identity);
            var saved = binding.SavedBinding;
            var positionOffset = saved?.PositionOffset ?? Vector3.zero;
            var rotationOffset = saved?.RotationOffset ?? Quaternion.identity;
            if (saved == null)
            {
                var sampled = vertices.Select(vertex => avatarRoot.InverseTransformPoint(vertex.WorldPoint)).ToArray();
                var frame = Quaternion.Inverse(GetFrame(sampled, restFrame));
                positionOffset = frame * (avatarRoot.InverseTransformPoint(destination.position) - GetCenter(sampled));
                rotationOffset = frame * Quaternion.Inverse(avatarRoot.rotation) * destination.rotation;
            }

            var rest = ToLocalPose(restPoints, restFrame);
            var motion = new BlendshapeMotion(rest);
            var meshDeltas = new Vector3[mesh.vertexCount];
            var points = new Vector3[vertices.Length];
            for (var shape = 0; shape < mesh.blendShapeCount; shape++)
            {
                var frames = ReadBlendShapeFrames(mesh, shape, vertexIndices, meshDeltas);
                if (frames.All(frame => frame.deltas.All(delta => delta.Equals(Vector3.zero)))) continue;
                // Transform each sampled delta with the same frozen skinning as its rest vertex.
                foreach (var (_, deltas) in frames)
                for (var slot = 0; slot < vertices.Length; slot++)
                {
                    var delta = deltas[slot];
                    deltas[slot] = skin[slot].Aggregate(Vector3.zero, (sum, influence) =>
                        sum + influence.matrix.MultiplyVector(delta) * influence.weight);
                }

                var poses = new List<(float time, Pose pose)> { (0f, rest) };
                var faceFrame = restFrame;
                for (var frame = 1; frame < frames.Count; frame++)
                {
                    var (start, from) = frames[frame - 1];
                    var (end, to) = frames[frame];
                    // As with baked surface rotation, subdivide the linear vertex deltas for rotation.
                    var steps = vertices.Length == 3 ? Mathf.CeilToInt((end - start) / 5f) : 1;
                    for (var step = 1; step <= steps; step++)
                    {
                        var t = (float)step / steps;
                        for (var slot = 0; slot < points.Length; slot++)
                            points[slot] = restPoints[slot] + Vector3.LerpUnclamped(from[slot], to[slot], t);
                        faceFrame = GetFrame(points, faceFrame);
                        var pose = ToLocalPose(points, faceFrame);
                        pose.rotation = MatchHemisphere(pose.rotation, poses[poses.Count - 1].pose.rotation);
                        poses.Add((Mathf.LerpUnclamped(start, end, t) / 100f, pose));
                    }
                }

                var curves = new List<(string property, AnimationCurve curve)>();
                if (poses.Any(entry => (entry.pose.position - rest.position).sqrMagnitude > 1e-14f))
                {
                    for (var axis = 0; axis < 3; axis++)
                        curves.Add(($"m_LocalPosition.{"xyz"[axis]}", LinearCurve(poses.Select(entry =>
                            new Keyframe(entry.time, entry.pose.position[axis])).ToArray())));
                }
                var inverseRest = Quaternion.Inverse(rest.rotation);
                if (poses.Any(entry =>
                    {
                        var delta = inverseRest * entry.pose.rotation;
                        return new Vector3(delta.x, delta.y, delta.z).sqrMagnitude > 1e-12f;
                    }))
                {
                    for (var axis = 0; axis < 4; axis++)
                        curves.Add(($"m_LocalRotation.{"xyzw"[axis]}", LinearCurve(poses.Select(entry =>
                            new Keyframe(entry.time, entry.pose.rotation[axis])).ToArray())));
                }
                if (curves.Count > 0) motion.Curves.Add(shape, curves);
            }
            return motion;

            Vector3 GetCenter(Vector3[] triangle) => triangle.Length == 1 ? triangle[0] :
                triangle[0] * weights.x + triangle[1] * weights.y + triangle[2] * weights.z;

            Quaternion GetFrame(Vector3[] triangle, Quaternion fallback)
            {
                if (triangle.Length == 1) return fallback;
                Quaternion rotation;
                var valid = binding.SavedBinding != null
                    ? binding.Surface.TryFrame(triangle[0], triangle[1], triangle[2], out rotation)
                    : TryGetFaceRotation(triangle[1] - triangle[0], triangle[2] - triangle[0], out rotation);
                return valid ? rotation : fallback;
            }

            Pose ToLocalPose(Vector3[] triangle, Quaternion frame) =>
                new(avatarToParent.MultiplyPoint3x4(GetCenter(triangle) + frame * positionOffset),
                    avatarToParentRotation * frame * rotationOffset);
        }

        private static void CreateBakedConstraint(Transform avatarRoot, AnimatorServicesContext animator,
            ILookup<Transform, VRCPhysBone> physBones, Binding binding, int index,
            Action<SkinnedMeshRenderer, int, EditorCurveBinding, AnimationCurve> addCurve,
            List<Action> initializeConstraints)
        {
            var pointWeights = binding.Barycentric;
            if (binding.Vertices.Length == 1)
                pointWeights = Vector3.right;
            else if (binding.VertexSlot >= 0)
                pointWeights[binding.VertexSlot] = 1f;
            var weightedInfluences = binding.Vertices.SelectMany((vertex, slot) =>
            {
                var sum = vertex.Influences.Sum(influence => influence.Weight);
                return vertex.Influences.Select(influence =>
                    (vertex, influence, weight: pointWeights[slot] * influence.Weight / sum));
            }).Where(entry => entry.weight > 0f);

            var proxies = new List<Proxy>();
            var sources = new List<VRCConstraintSource>();
            foreach (var group in weightedInfluences.GroupBy(entry => (entry.influence.Bone, entry.influence.BindPose)))
            {
                var (bone, bindPose) = group.Key;
                var weight = group.Sum(entry => entry.weight);
                var samples = group.Select(entry => (index: entry.vertex.Index, weight: entry.weight / weight)).ToArray();
                var rest = group.Aggregate(Vector3.zero,
                    (point, entry) => point + entry.vertex.BindPoint * (entry.weight / weight));
                var proxy = CreateChild(bone, $"RNE Skinned Mesh Constraint {index + 1} Source");
                proxy.localPosition = bindPose.MultiplyPoint3x4(rest);
                ExcludeFromPhysBones(proxy, avatarRoot, physBones);
                proxies.Add(new Proxy(samples, proxy, bindPose, binding.Vertices.Length == 3 ? binding.Vertices : null));
                sources.Add(new VRCConstraintSource(proxy, weight));
            }

            AddBlendShapeCurves(animator, binding.Renderer, proxies, addCurve);
            var destination = binding.Destination;
            ExcludeFromPhysBones(destination, avatarRoot, physBones);
            initializeConstraints.Add(() =>
            {
                if (binding.SavedBinding != null && !binding.TryApplySavedPose(avatarRoot, ReadWorldVertices(binding.Renderer))) return;
                // Use the baked initial source poses when preserving the destination's authored offset.
                var center = sources.Aggregate(Vector3.zero,
                    (point, source) => point + source.SourceTransform.position * source.Weight);
                var positionOffset = destination.position - center;
                for (var i = 0; i < sources.Count; i++)
                {
                    var source = sources[i];
                    var inverseRotation = Quaternion.Inverse(source.SourceTransform.rotation);
                    source.ParentPositionOffset = inverseRotation * positionOffset;
                    source.ParentRotationOffset = (inverseRotation * destination.rotation).eulerAngles;
                    sources[i] = source;
                }
                var constraint = destination.gameObject.AddComponent<VRCParentConstraint>();
                constraint.PositionAtRest = destination.localPosition;
                constraint.RotationAtRest = destination.localEulerAngles;
                Configure(constraint, sources);
            });
        }

        internal static bool TryBakeBinding(RNESkinnedMeshConstraint component, Transform avatarRoot,
            out SkinnedMeshSurfaceBinding saved, out string failure)
        {
            saved = null;
            failure = RneEditorLanguage.Text("Assign a source mesh and sample target within the same avatar.",
                "同じアバター内の追従先メッシュとサンプル位置を指定してください。");
            var renderer = AvatarRelativeReference.Resolve(avatarRoot, component.SourceMesh, component.SourceMeshPath);
            var target = AvatarRelativeReference.Resolve(avatarRoot, component.SampleTarget, component.SampleTargetPath);
            if (target == null && string.IsNullOrEmpty(component.SampleTargetPath)) target = component.transform;
            if (renderer == null || renderer.sharedMesh == null || !renderer.transform.IsChildOf(avatarRoot) ||
                target == null || !target.IsChildOf(avatarRoot)) return false;
            var binding = Sample(component, renderer, target.position, avatarRoot, authoring: true);
            failure = RneEditorLanguage.Text("The closest point has no usable triangle. Check the Console for mesh or skinning errors.",
                "最も近い点に使用できる三角形がありません。Console でメッシュやスキニングのエラーを確認してください。");
            if (binding == null || binding.Vertices.Length != 3) return false;

            var mesh = renderer.sharedMesh;
            var uv = mesh.uv;
            failure = RneEditorLanguage.Text("The source mesh has no complete UV0 channel.",
                "追従先メッシュの UV0 チャンネルが不足しています。");
            if (uv.Length != mesh.vertexCount) return false;
            var a = binding.Vertices[0];
            var b = binding.Vertices[1];
            var c = binding.Vertices[2];
            var weights = binding.VertexSlot < 0 ? binding.Barycentric : Vector3.zero;
            if (binding.VertexSlot >= 0) weights[binding.VertexSlot] = 1f;
            var point = new SurfacePoint(a.Index, b.Index, c.Index, weights, uv[b.Index] - uv[a.Index],
                uv[c.Index] - uv[a.Index]);
            var localA = avatarRoot.InverseTransformPoint(a.WorldPoint);
            var localB = avatarRoot.InverseTransformPoint(b.WorldPoint);
            var localC = avatarRoot.InverseTransformPoint(c.WorldPoint);
            failure = RneEditorLanguage.Text("The selected triangle has degenerate UV0 or is collapsed in the current pose.",
                "選択した三角形の UV0 に面積がないか、現在の姿勢で三角形がつぶれています。");
            if (!point.TryFrame(localA, localB, localC, out var frame)) return false;
            failure = RneEditorLanguage.Text("The selected triangle is degenerate in the undeformed mesh.",
                "変形前のメッシュで、選択した三角形に面積がありません。");
            if (!SurfacePoint.TryNormal(b.BindPoint - a.BindPoint, c.BindPoint - a.BindPoint, out var restNormal))
                return false;

            var inverseFrame = Quaternion.Inverse(frame);
            var candidate = new SkinnedMeshSurfaceBinding
            {
                IsBaked = true,
                UV = uv[a.Index] * weights.x + uv[b.Index] * weights.y + uv[c.Index] * weights.z,
                RestPosition = point.Position(a.BindPoint, b.BindPoint, c.BindPoint),
                RestNormal = restNormal,
                PositionOffset = inverseFrame * (avatarRoot.InverseTransformPoint(component.transform.position) -
                    point.Position(localA, localB, localC)),
                RotationOffset = inverseFrame * Quaternion.Inverse(avatarRoot.rotation) * component.transform.rotation
            };
            failure = RneEditorLanguage.Text("The UV0 and undeformed geometry do not identify a unique surface.",
                "UV0 と変形前の形状から取り付け面を一意に特定できません。");
            if (!SkinnedMeshSurfaceBinding.TryResolve(mesh, candidate, out _)) return false;
            saved = candidate;
            failure = null;
            return true;
        }

        private static Vector3[] ReadWorldVertices(SkinnedMeshRenderer renderer, bool useScale = false)
        {
            var baked = new Mesh();
            try
            {
                renderer.BakeMesh(baked, useScale);
                return baked.vertices.Select(renderer.transform.TransformPoint).ToArray();
            }
            finally
            {
                Object.DestroyImmediate(baked);
            }
        }

        private static Binding Sample(RNESkinnedMeshConstraint component, SkinnedMeshRenderer renderer,
            Vector3 sample, Transform avatarRoot, SkinnedMeshSurfaceBinding saved = null, bool authoring = false)
        {
            var mesh = renderer.sharedMesh;
            if (mesh.vertexCount == 0)
            {
                Warn(component, "The source mesh needs readable vertices.");
                return null;
            }

            SurfacePoint resolved = default;
            if (saved != null && !SkinnedMeshSurfaceBinding.TryResolve(mesh, saved, out resolved))
            {
                Warn(component, "The baked surface could not be identified. Re-bake the binding.");
                return null;
            }
            var skin = new Skinning(renderer, avatarRoot);
            if (!skin.IsValid)
            {
                Warn(component, "The source mesh has no usable skin weights.");
                return null;
            }

            // Baked bone-only bindings need just their three vertices. Unbaked bindings search the whole surface.
            var worldVertices = component.FollowsBonesOnly
                ? (saved != null ? null : skin.ReadWorldPoints())
                : ReadWorldVertices(renderer, useScale: saved == null && !authoring && !component.FollowsBlendshapeOnly);
            if (worldVertices != null && worldVertices.Length != mesh.vertexCount)
            {
                Warn(component, "The baked mesh does not preserve the source vertex indices.");
                return null;
            }

            var triangles = saved != null ? Array.Empty<int>() : Enumerable.Range(0, mesh.subMeshCount)
                .Where(submesh => mesh.GetTopology(submesh) == MeshTopology.Triangles)
                .SelectMany(submesh => mesh.GetIndices(submesh)).ToArray();
            var face = default(Face);
            var nearest = -1;
            var barycentric = Vector3.zero;

            if (saved != null)
            {
                face = new Face(resolved.A, resolved.B, resolved.C);
                barycentric = resolved.Weights;
            }
            else if (component.BindMethod == RNESkinnedMeshConstraint.BindingMethod.ClosestVertex)
            {
                var best = float.PositiveInfinity;
                for (var i = 0; i < worldVertices.Length; i++)
                {
                    var distance = (worldVertices[i] - sample).sqrMagnitude;
                    if (!(distance < best)) continue;
                    nearest = i;
                    best = distance;
                }

                var bestArea = 0f;
                for (var i = 0; i < triangles.Length; i += 3)
                {
                    var candidate = new Face(triangles[i], triangles[i + 1], triangles[i + 2]);
                    if (candidate.A != nearest && candidate.B != nearest && candidate.C != nearest) continue;
                    var ab = worldVertices[candidate.B] - worldVertices[candidate.A];
                    var ac = worldVertices[candidate.C] - worldVertices[candidate.A];
                    var area = Vector3.Cross(ab, ac).sqrMagnitude;
                    if (!HasSurface(area, ab, ac)) continue;
                    if (area <= bestArea) continue;
                    face = candidate;
                    bestArea = area;
                }

                if (bestArea == 0f)
                {
                    if (nearest < 0)
                    {
                        Warn(component, "No valid vertex could be sampled.");
                        return null;
                    }
                    Warn(component, "The nearest vertex has no non-degenerate triangle. Using bone rotation.");
                    face = new Face(nearest, -1, -1);
                }
            }
            else
            {
                var best = float.PositiveInfinity;
                for (var i = 0; i < triangles.Length; i += 3)
                {
                    var candidate = new Face(triangles[i], triangles[i + 1], triangles[i + 2]);
                    var a = worldVertices[candidate.A];
                    var b = worldVertices[candidate.B];
                    var c = worldVertices[candidate.C];
                    var ab = b - a;
                    var ac = c - a;
                    var normal = Vector3.Cross(ab, ac);
                    if (!HasSurface(normal.sqrMagnitude, ab, ac)) continue;

                    var candidateWeights = ClosestBarycentric(sample, a, b, c, normal);
                    var distance = (a * candidateWeights.x + b * candidateWeights.y + c * candidateWeights.z - sample).sqrMagnitude;
                    if (!(distance < best)) continue;
                    face = candidate;
                    barycentric = candidateWeights;
                    best = distance;
                }

                if (float.IsPositiveInfinity(best))
                {
                    Warn(component, "No non-degenerate triangle could be sampled.");
                    return null;
                }
            }

            var indices = face.B >= 0 ? new[] { face.A, face.B, face.C } : new[] { face.A };
            var vertices = new Vertex[indices.Length];
            for (var slot = 0; slot < indices.Length; slot++)
            {
                var vertex = indices[slot];
                if (!skin.TryReadVertex(vertex, out var influences, out var failure))
                {
                    Warn(component, failure);
                    return null;
                }
                var bindPoint = skin.BindPoints[vertex];
                var worldPoint = worldVertices == null ? SkinPoint(bindPoint, influences) : worldVertices[vertex];
                vertices[slot] = new Vertex(vertex, worldPoint, bindPoint, influences);
            }

            if (saved != null && !resolved.TryPose(vertices[0].WorldPoint, vertices[1].WorldPoint, vertices[2].WorldPoint,
                avatarRoot, saved, out _))
            {
                Warn(component, "The baked surface is degenerate in the current pose.");
                return null;
            }
            return new Binding(component.transform, renderer, vertices, Array.IndexOf(indices, nearest), barycentric,
                saved, resolved);
        }

        internal static Func<Pose?> CreateBonePreviewSampler(SkinnedMeshRenderer renderer, SurfacePoint point,
            Transform avatarRoot, SkinnedMeshSurfaceBinding saved, Func<Transform, Transform> getShadow)
        {
            var skin = new Skinning(renderer, avatarRoot);
            if (!skin.IsValid) return null;
            var indices = new[] { point.A, point.B, point.C };
            var positions = new Vector3[3];
            var influences = new Influence[3][];
            for (var i = 0; i < indices.Length; i++)
            {
                if (!skin.TryReadVertex(indices[i], out var weights, out _)) return null;
                positions[i] = skin.BindPoints[indices[i]];
                influences[i] = weights.Select(influence =>
                    new Influence(getShadow(influence.Bone), influence.BindPose, influence.Weight)).ToArray();
            }

            return () =>
            {
                if (avatarRoot == null || influences.Any(weights => weights.Any(influence => influence.Bone == null)))
                    return null;
                return point.TryPose(SkinPoint(positions[0], influences[0]), SkinPoint(positions[1], influences[1]),
                    SkinPoint(positions[2], influences[2]), avatarRoot, saved, out var pose) ? pose : null;
            };
        }

        private static Vector3 SkinPoint(Vector3 bindPoint, Influence[] influences)
        {
            var point = Vector3.zero;
            var total = 0f;
            foreach (var influence in influences)
            {
                point += influence.Bone.TransformPoint(influence.BindPose.MultiplyPoint3x4(bindPoint)) * influence.Weight;
                total += influence.Weight;
            }
            return point / total;
        }

        private static bool DependsOn(Transform transform, Transform destination,
            ILookup<Transform, VRCConstraintBase> constraints,
            Dictionary<Transform, IEnumerable<Transform>> plannedSources, HashSet<Transform> visited)
        {
            if (transform == null || !visited.Add(transform)) return false;
            if (transform == destination || DependsOn(transform.parent, destination, constraints, plannedSources, visited))
                return true;
            if (plannedSources.TryGetValue(transform, out var sources) &&
                sources.Any(source => DependsOn(source, destination, constraints, plannedSources, visited)))
                return true;

            foreach (var constraint in constraints[transform])
            {
                for (var i = 0; i < constraint.SourceCount; i++)
                {
                    if (DependsOn(constraint.GetSource(i).SourceTransform, destination, constraints, plannedSources, visited))
                        return true;
                }
                if (constraint is VRCAimConstraint aim &&
                    DependsOn(aim.WorldUpTransform, destination, constraints, plannedSources, visited))
                    return true;
            }

            foreach (var constraint in transform.GetComponents<UnityEngine.Animations.IConstraint>())
            {
                for (var i = 0; i < constraint.sourceCount; i++)
                {
                    if (DependsOn(constraint.GetSource(i).sourceTransform, destination, constraints, plannedSources, visited))
                        return true;
                }
            }
            return false;
        }

        private static bool HasSurface(float normalLengthSquared, Vector3 ab, Vector3 ac)
        {
            return normalLengthSquared > 1e-12f * ab.sqrMagnitude * ac.sqrMagnitude;
        }

        private static Vector3 ClosestBarycentric(Vector3 point, Vector3 a, Vector3 b, Vector3 c, Vector3 normal)
        {
            var normalLength = normal.sqrMagnitude;
            var u = Vector3.Dot(Vector3.Cross(b - point, c - point), normal) / normalLength;
            var v = Vector3.Dot(Vector3.Cross(c - point, a - point), normal) / normalLength;
            var w = 1f - u - v;
            if (u >= 0f && v >= 0f && w >= 0f) return new Vector3(u, v, w);

            // For an exterior projection the constrained closest point is on one of the three segments.
            var ab = SegmentParameter(point, a, b);
            var bc = SegmentParameter(point, b, c);
            var ca = SegmentParameter(point, c, a);
            var dab = (Vector3.LerpUnclamped(a, b, ab) - point).sqrMagnitude;
            var dbc = (Vector3.LerpUnclamped(b, c, bc) - point).sqrMagnitude;
            var dca = (Vector3.LerpUnclamped(c, a, ca) - point).sqrMagnitude;
            if (dab <= dbc && dab <= dca) return new Vector3(1f - ab, ab, 0f);
            if (dbc <= dca) return new Vector3(0f, 1f - bc, bc);
            return new Vector3(ca, 0f, 1f - ca);
        }

        private static float SegmentParameter(Vector3 point, Vector3 start, Vector3 end)
        {
            var edge = end - start;
            return Mathf.Clamp01(Vector3.Dot(point - start, edge) / edge.sqrMagnitude);
        }

        private static void CreateConstraints(Transform avatarRoot, AnimatorServicesContext animator,
            ILookup<Transform, VRCPhysBone> physBones, Binding binding, int index,
            Action<SkinnedMeshRenderer, int, EditorCurveBinding, AnimationCurve> addCurve,
            List<Action> initializeConstraints, bool boneOnly)
        {
            var name = boneOnly ? $"RNE Skinned Mesh Bone Constraint {index + 1}" :
                $"RNE Skinned Mesh Constraint {index + 1}";
            var helpers = CreateChild(avatarRoot, name);
            ExcludeFromPhysBones(helpers, avatarRoot, physBones);
            var anchors = new Transform[binding.Vertices.Length];
            var proxies = new List<Proxy>();
            for (var vertexIndex = 0; vertexIndex < binding.Vertices.Length; vertexIndex++)
            {
                var vertex = binding.Vertices[vertexIndex];
                var anchor = CreateChild(helpers, $"Vertex {vertexIndex + 1}");
                anchors[vertexIndex] = anchor;
                anchor.position = vertex.WorldPoint;
                var sum = vertex.Influences.Sum(influence => influence.Weight);
                var sources = new List<VRCConstraintSource>();

                foreach (var influence in vertex.Influences)
                {
                    var proxy = CreateChild(influence.Bone, $"{name} Vertex {vertexIndex + 1}");
                    proxy.localPosition = influence.BindPose.MultiplyPoint3x4(vertex.BindPoint);
                    ExcludeFromPhysBones(proxy, avatarRoot, physBones);
                    if (!boneOnly) proxies.Add(new Proxy(vertex.Index, proxy, influence.BindPose));
                    var source = new VRCConstraintSource(proxy, influence.Weight / sum);
                    if (anchors.Length == 1)
                        source.ParentRotationOffset = (Quaternion.Inverse(proxy.rotation) * anchor.rotation).eulerAngles;
                    sources.Add(source);
                }

                if (anchors.Length == 1)
                {
                    var parent = anchor.gameObject.AddComponent<VRCParentConstraint>();
                    parent.PositionAtRest = anchor.localPosition;
                    parent.RotationAtRest = anchor.localEulerAngles;
                    Configure(parent, sources);
                }
                else
                {
                    var position = anchor.gameObject.AddComponent<VRCPositionConstraint>();
                    position.PositionAtRest = anchor.localPosition;
                    Configure(position, sources);
                }
            }

            var attachment = anchors[0];
            if (anchors.Length == 3)
                attachment = CreateSurfaceFrame(helpers, anchors, binding.VertexSlot, binding.Barycentric);

            var destination = binding.Destination;
            ExcludeFromPhysBones(destination, avatarRoot, physBones);
            if (binding.SavedBinding != null)
            {
                initializeConstraints.Add(() =>
                {
                    Vector3[] points;
                    if (boneOnly)
                        points = binding.Vertices.Select(vertex => SkinPoint(vertex.BindPoint, vertex.Influences)).ToArray();
                    else
                    {
                        var world = ReadWorldVertices(binding.Renderer);
                        points = binding.Vertices.Select(vertex => world[vertex.Index]).ToArray();
                    }
                    if (!binding.TryApplySavedPose(avatarRoot, points[0], points[1], points[2])) return;
                    for (var i = 0; i < anchors.Length; i++) anchors[i].position = points[i];
                    var a = anchors[0].position;
                    var ab = anchors[1].position - a;
                    if (!SurfacePoint.TryNormal(ab, anchors[2].position - a, out var normal)) return;
                    attachment.SetPositionAndRotation(
                        binding.Surface.Position(a, anchors[1].position, anchors[2].position),
                        Quaternion.LookRotation(normal, Vector3.Cross(normal, ab / ab.magnitude)));
                    AttachDestination();
                });
            }
            else
            {
                AttachDestination();
            }
            if (!boneOnly) AddBlendShapeCurves(animator, binding.Renderer, proxies, addCurve);

            void AttachDestination()
            {
                var constraint = destination.gameObject.AddComponent<VRCParentConstraint>();
                constraint.PositionAtRest = destination.localPosition;
                constraint.RotationAtRest = destination.localEulerAngles;
                var inverseRotation = Quaternion.Inverse(attachment.rotation);
                var offsetSource = new VRCConstraintSource(attachment, 1f)
                {
                    ParentPositionOffset = inverseRotation * (destination.position - attachment.position),
                    ParentRotationOffset = (inverseRotation * destination.rotation).eulerAngles
                };
                Configure(constraint, new List<VRCConstraintSource> { offsetSource });
            }
        }

        private static void ExcludeFromPhysBones(Transform target, Transform avatarRoot,
            ILookup<Transform, VRCPhysBone> physBones)
        {
            // The generated children read or receive a pose. A PhysBone on an ancestor must not write them.
            for (var ancestor = target.parent; ancestor != null; ancestor = ancestor.parent)
            {
                foreach (var physBone in physBones[ancestor])
                {
                    if (physBone.ignoreTransforms == null)
                        physBone.ignoreTransforms = new List<Transform>();
                    if (!physBone.ignoreTransforms.Any(ignored => ignored != null && target.IsChildOf(ignored)))
                        physBone.ignoreTransforms.Add(target);
                }

                if (ancestor == avatarRoot) break;
            }
        }

        private static Transform CreateSurfaceFrame(Transform helpers, Transform[] anchors, int vertexSlot, Vector3 barycentric)
        {
            var a = anchors[0];
            var b = anchors[1];
            var c = anchors[2];
            var ab = b.position - a.position;
            var ac = c.position - a.position;
            var normal = Vector3.Cross(ab, ac);
            var unitNormal = normal / normal.magnitude;
            var rotation = Quaternion.LookRotation(unitNormal, Vector3.Cross(unitNormal, ab / ab.magnitude));

            // Separate position and rotation targets make the constraint dependencies explicit.
            var orientation = CreateChild(a, "Face Orientation");
            orientation.rotation = rotation;
            var aim = orientation.gameObject.AddComponent<VRCAimConstraint>();
            aim.AimAxis = Vector3.right;
            aim.UpAxis = Vector3.up;
            aim.WorldUp = VRCConstraintBase.WorldUpType.ObjectUp;
            aim.WorldUpTransform = c;
            aim.RotationAtRest = orientation.localEulerAngles;
            Configure(aim, new List<VRCConstraintSource> { new VRCConstraintSource(b, 1f) });

            Transform point;
            if (vertexSlot >= 0)
            {
                point = anchors[vertexSlot];
            }
            else
            {
                point = CreateChild(helpers, "Face Point");
                var sources = new List<VRCConstraintSource>();
                var worldPoint = Vector3.zero;
                for (var i = 0; i < anchors.Length; i++)
                {
                    worldPoint += anchors[i].position * barycentric[i];
                    if (barycentric[i] > 0f) sources.Add(new VRCConstraintSource(anchors[i], barycentric[i]));
                }
                point.position = worldPoint;
                var position = point.gameObject.AddComponent<VRCPositionConstraint>();
                position.PositionAtRest = point.localPosition;
                Configure(position, sources);
            }

            var frame = CreateChild(point, "Surface Frame");
            frame.rotation = rotation;
            var rotationConstraint = frame.gameObject.AddComponent<VRCRotationConstraint>();
            rotationConstraint.RotationAtRest = frame.localEulerAngles;
            Configure(rotationConstraint, new List<VRCConstraintSource> { new VRCConstraintSource(orientation, 1f) });
            return frame;
        }

        private static Transform CreateChild(Transform parent, string name)
        {
            var uniqueName = name;
            for (var i = 2; parent.Find(uniqueName) != null; i++) uniqueName = $"{name} {i}";
            var child = new GameObject(uniqueName).transform;
            child.SetParent(parent, false);
            return child;
        }

        private static void Configure(VRCConstraintBase constraint, List<VRCConstraintSource> sources)
        {
            constraint.SetSources(sources.ToArray());
            constraint.GlobalWeight = 1f;
            constraint.SolveInLocalSpace = false;
            constraint.SmoothingFactor = 0f;
            constraint.Locked = true;
            constraint.IsActive = true;
            constraint.ApplyConfigurationChanges();
        }

        private static void AddBlendShapeCurves(AnimatorServicesContext animator, SkinnedMeshRenderer renderer,
            List<Proxy> proxies, Action<SkinnedMeshRenderer, int, EditorCurveBinding, AnimationCurve> addCurve)
        {
            var mesh = renderer.sharedMesh;
            var deltas = new Vector3[mesh.vertexCount];
            var vertices = proxies.SelectMany(proxy => proxy.Samples.Select(sample => sample.index)
                .Concat(proxy.Face == null ? Enumerable.Empty<int>() : proxy.Face.Select(vertex => vertex.Index)))
                .Distinct().ToArray();
            var vertexSlots = vertices.Select((vertex, i) => (vertex, i)).ToDictionary(entry => entry.vertex, entry => entry.i);
            for (var shape = 0; shape < mesh.blendShapeCount; shape++)
            {
                var frames = ReadBlendShapeFrames(mesh, shape, vertices, deltas);
                if (frames.Count == 1) continue;

                foreach (var proxy in proxies)
                {
                    var points = frames.Select(frame => proxy.RestPosition + proxy.BindPose.MultiplyVector(
                        proxy.Samples.Aggregate(Vector3.zero, (delta, sample) =>
                            delta + frame.deltas[vertexSlots[sample.index]] * sample.weight))).ToArray();
                    if (points.Any(point => !point.Equals(proxy.RestPosition)))
                    {
                        var path = animator.ObjectPathRemapper.GetVirtualPathForObject(proxy.Transform);
                        // Write all three channels so additive blending preserves the full position.
                        for (var axis = 0; axis < 3; axis++)
                        {
                            var keys = new Keyframe[frames.Count];
                            for (var i = 0; i < frames.Count; i++)
                                keys[i] = new Keyframe(frames[i].weight / 100f, points[i][axis]);
                            addCurve(renderer, shape, EditorCurveBinding.FloatCurve(path, typeof(Transform),
                                $"m_LocalPosition.{"xyz"[axis]}"), LinearCurve(keys));
                        }
                    }
                    if (proxy.Face != null)
                        AddRotationCurves(animator, renderer, shape, proxy, frames, vertexSlots, addCurve);
                }
            }
        }

        private static List<(float weight, Vector3[] deltas)> ReadBlendShapeFrames(Mesh mesh, int shape,
            int[] vertices, Vector3[] deltas)
        {
            var frames = new List<(float weight, Vector3[] deltas)> { (0f, new Vector3[vertices.Length]) };
            for (var frame = 0; frame < mesh.GetBlendShapeFrameCount(shape); frame++)
            {
                var weight = mesh.GetBlendShapeFrameWeight(shape, frame);
                if (!(weight > 0f)) continue;
                mesh.GetBlendShapeFrameVertices(shape, frame, deltas, null, null);
                frames.Add((weight, vertices.Select(vertex => deltas[vertex]).ToArray()));
                if (weight >= 100f) break;
            }
            var last = frames[frames.Count - 1];
            if (frames.Count == 1 || last.weight == 100f) return frames;

            var previous = frames[frames.Count - 2];
            var fraction = (100f - previous.weight) / (last.weight - previous.weight);
            var end = previous.deltas.Select((delta, i) =>
                Vector3.LerpUnclamped(delta, last.deltas[i], fraction)).ToArray();
            if (last.weight > 100f) frames.RemoveAt(frames.Count - 1);
            frames.Add((100f, end));
            return frames;
        }

        private static Quaternion MatchHemisphere(Quaternion rotation, Quaternion previous) =>
            Quaternion.Dot(previous, rotation) < 0f
                ? new Quaternion(-rotation.x, -rotation.y, -rotation.z, -rotation.w)
                : rotation;

        private static void AddRotationCurves(AnimatorServicesContext animator, SkinnedMeshRenderer renderer, int shape,
            Proxy proxy, List<(float weight, Vector3[] deltas)> frames, Dictionary<int, int> vertexSlots,
            Action<SkinnedMeshRenderer, int, EditorCurveBinding, AnimationCurve> addCurve)
        {
            var face = proxy.Face;
            var a = face[0].BindPoint;
            var b = face[1].BindPoint;
            var c = face[2].BindPoint;
            var bindPose = proxy.BindPose;
            var restAB = b - a;
            var restAC = c - a;
            if (!TryGetFaceRotation(bindPose.MultiplyVector(restAB), bindPose.MultiplyVector(restAC), out var rest))
                return;

            var ai = vertexSlots[face[0].Index];
            var bi = vertexSlots[face[1].Index];
            var ci = vertexSlots[face[2].Index];
            if (frames.All(frame => frame.deltas[ai].Equals(frame.deltas[bi]) &&
                frame.deltas[ai].Equals(frame.deltas[ci]))) return;

            var inverseRest = Quaternion.Inverse(rest);
            var keys = new List<(float time, Quaternion rotation)> { (0f, Quaternion.identity) };
            for (var frame = 1; frame < frames.Count; frame++)
            {
                var (start, from) = frames[frame - 1];
                var (end, to) = frames[frame];
                // The edges are linear between mesh frames, but their orientation is not.
                var steps = Mathf.CeilToInt((end - start) / 5f);
                for (var step = 1; step <= steps; step++)
                {
                    var t = (float)step / steps;
                    var da = Vector3.LerpUnclamped(from[ai], to[ai], t);
                    var db = Vector3.LerpUnclamped(from[bi], to[bi], t);
                    var dc = Vector3.LerpUnclamped(from[ci], to[ci], t);
                    var previous = keys[keys.Count - 1].rotation;
                    var rotation = TryGetFaceRotation(bindPose.MultiplyVector(restAB + db - da),
                        bindPose.MultiplyVector(restAC + dc - da), out var pose) ? pose * inverseRest : previous;
                    keys.Add((Mathf.LerpUnclamped(start, end, t) / 100f, MatchHemisphere(rotation, previous)));
                }
            }

            if (keys.All(key => Quaternion.Angle(Quaternion.identity, key.rotation) < 0.001f)) return;

            var path = animator.ObjectPathRemapper.GetVirtualPathForObject(proxy.Transform);
            for (var axis = 0; axis < 4; axis++)
            {
                var curve = new Keyframe[keys.Count];
                for (var i = 0; i < keys.Count; i++)
                    curve[i] = new Keyframe(keys[i].time, keys[i].rotation[axis]);
                addCurve(renderer, shape, EditorCurveBinding.FloatCurve(path, typeof(Transform),
                    $"m_LocalRotation.{"xyzw"[axis]}"), LinearCurve(curve));
            }
        }

        private static bool TryGetFaceRotation(Vector3 ab, Vector3 ac, out Quaternion rotation)
        {
            var normal = Vector3.Cross(ab, ac);
            if (!HasSurface(normal.sqrMagnitude, ab, ac))
            {
                rotation = Quaternion.identity;
                return false;
            }
            var unitNormal = normal / normal.magnitude;
            rotation = Quaternion.LookRotation(unitNormal, Vector3.Cross(unitNormal, ab / ab.magnitude));
            return true;
        }

        private static AnimationCurve LinearCurve(Keyframe[] keys)
        {
            var curve = new AnimationCurve(keys);
            for (var i = 0; i < keys.Length; i++)
            {
                AnimationUtility.SetKeyLeftTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
                AnimationUtility.SetKeyRightTangentMode(curve, i, AnimationUtility.TangentMode.Linear);
            }
            return curve;
        }

        private static void Warn(Object context, string message)
        {
            Debug.LogWarning($"[RNE Skinned Mesh Constraint] {message}", context);
        }

        private readonly struct Face
        {
            internal readonly int A;
            internal readonly int B;
            internal readonly int C;

            internal Face(int a, int b, int c) => (A, B, C) = (a, b, c);
        }

        private readonly struct Influence
        {
            internal readonly Transform Bone;
            internal readonly Matrix4x4 BindPose;
            internal readonly float Weight;

            internal Influence(Transform bone, Matrix4x4 bindPose, float weight) =>
                (Bone, BindPose, Weight) = (bone, bindPose, weight);
        }

        private sealed class Skinning
        {
            internal readonly Vector3[] BindPoints;
            private readonly NativeArray<BoneWeight1> _weights;
            private readonly int[] _starts;
            private readonly Transform[] _bones;
            private readonly Matrix4x4[] _bindPoses;
            internal bool IsValid { get; }

            internal Skinning(SkinnedMeshRenderer renderer, Transform avatarRoot)
            {
                var mesh = renderer.sharedMesh;
                BindPoints = mesh.vertices;
                _bindPoses = mesh.bindposes;
                _bones = renderer.bones;
                for (var index = 0; index < _bones.Length; index++)
                    if (index >= _bindPoses.Length || _bones[index] == null || !_bones[index].IsChildOf(avatarRoot))
                        _bones[index] = null;

                var counts = mesh.GetBonesPerVertex();
                _weights = mesh.GetAllBoneWeights();
                if (counts.Length != BindPoints.Length) return;
                _starts = new int[counts.Length + 1];
                for (var index = 0; index < counts.Length; index++)
                    _starts[index + 1] = _starts[index] + counts[index];
                IsValid = _starts[counts.Length] <= _weights.Length;
            }

            internal bool TryReadVertex(int index, out Influence[] influences, out string failure)
            {
                influences = null;
                if (index < 0 || index >= BindPoints.Length)
                {
                    failure = "The sampled vertex has inconsistent skin weights.";
                    return false;
                }

                var list = new List<Influence>();
                for (var slot = _starts[index]; slot < _starts[index + 1]; slot++)
                {
                    var weight = _weights[slot];
                    if (!(weight.weight > 0f)) continue;
                    if (!IsValidBone(weight.boneIndex))
                    {
                        failure = "A sampled vertex uses an invalid bone or a bone outside this avatar.";
                        return false;
                    }
                    list.Add(new Influence(_bones[weight.boneIndex], _bindPoses[weight.boneIndex], weight.weight));
                }
                if (list.Count == 0)
                {
                    failure = "A sampled vertex has no positive bone weights.";
                    return false;
                }

                influences = list.ToArray();
                failure = null;
                return true;
            }

            internal Vector3[] ReadWorldPoints()
            {
                var matrices = new Matrix4x4[_bones.Length];
                for (var index = 0; index < _bones.Length; index++)
                    if (_bones[index] != null)
                        matrices[index] = _bones[index].localToWorldMatrix * _bindPoses[index];
                var vertices = new Vector3[BindPoints.Length];
                for (var index = 0; index < vertices.Length; index++)
                {
                    var total = 0f;
                    var point = Vector3.zero;
                    for (var slot = _starts[index]; slot < _starts[index + 1]; slot++)
                    {
                        var weight = _weights[slot];
                        if (!(weight.weight > 0f)) continue;
                        if (!IsValidBone(weight.boneIndex))
                        {
                            total = 0f;
                            break;
                        }
                        point += matrices[weight.boneIndex].MultiplyPoint3x4(BindPoints[index]) * weight.weight;
                        total += weight.weight;
                    }
                    // Non-finite points are skipped by the nearest-point search.
                    vertices[index] = total > 0f ? point / total : new Vector3(float.NaN, float.NaN, float.NaN);
                }
                return vertices;
            }

            private bool IsValidBone(int index) => index >= 0 && index < _bones.Length && _bones[index] != null;
        }

        private readonly struct Vertex
        {
            internal readonly int Index;
            internal readonly Vector3 WorldPoint;
            internal readonly Vector3 BindPoint;
            internal readonly Influence[] Influences;

            internal Vertex(int index, Vector3 worldPoint, Vector3 bindPoint, Influence[] influences) =>
                (Index, WorldPoint, BindPoint, Influences) = (index, worldPoint, bindPoint, influences);
        }

        private readonly struct Proxy
        {
            internal readonly (int index, float weight)[] Samples;
            internal readonly Transform Transform;
            internal readonly Matrix4x4 BindPose;
            internal readonly Vector3 RestPosition;
            internal readonly Vertex[] Face;

            internal Proxy(int vertex, Transform transform, Matrix4x4 bindPose) =>
                (Samples, Transform, BindPose, RestPosition, Face) =
                (new[] { (vertex, 1f) }, transform, bindPose, transform.localPosition, null);

            internal Proxy((int index, float weight)[] samples, Transform transform, Matrix4x4 bindPose, Vertex[] face) =>
                (Samples, Transform, BindPose, RestPosition, Face) =
                (samples, transform, bindPose, transform.localPosition, face);
        }

        private sealed class Binding
        {
            internal readonly Transform Destination;
            internal readonly SkinnedMeshRenderer Renderer;
            internal readonly Vertex[] Vertices;
            internal readonly int VertexSlot;
            internal readonly Vector3 Barycentric;
            internal readonly SkinnedMeshSurfaceBinding SavedBinding;
            internal readonly SurfacePoint Surface;

            internal Binding(Transform destination, SkinnedMeshRenderer renderer, Vertex[] vertices,
                int vertexSlot, Vector3 barycentric, SkinnedMeshSurfaceBinding savedBinding, SurfacePoint surface) =>
                (Destination, Renderer, Vertices, VertexSlot, Barycentric, SavedBinding, Surface) =
                (destination, renderer, vertices, vertexSlot, barycentric, savedBinding, surface);

            internal bool TryApplySavedPose(Transform avatarRoot, Vector3[] points)
                => TryApplySavedPose(avatarRoot, points[Surface.A], points[Surface.B], points[Surface.C]);

            internal bool TryApplySavedPose(Transform avatarRoot, Vector3 a, Vector3 b, Vector3 c)
            {
                if (!Surface.TryPose(a, b, c, avatarRoot, SavedBinding, out var pose))
                {
                    Warn(Destination, "The baked surface is degenerate in the current pose.");
                    return false;
                }
                Destination.SetPositionAndRotation(pose.position, pose.rotation);
                return true;
            }
        }
    }
}
