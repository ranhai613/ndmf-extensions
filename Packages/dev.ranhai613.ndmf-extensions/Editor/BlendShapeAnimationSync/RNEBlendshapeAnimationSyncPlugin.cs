using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using ranhai613.NDMFExtensions;

[assembly: ExportsPlugin(typeof(RNEBlendshapeAnimationSyncPlugin))]

namespace ranhai613.NDMFExtensions
{
    public class RNEBlendshapeAnimationSyncPlugin : Plugin<RNEBlendshapeAnimationSyncPlugin>
    {

        public override string QualifiedName => "ranhai613.NDMFExtensions.RNEBlendshapeAnimationSyncPlugin";

        public override string DisplayName => "Ranhai's NDMF Extensions";

        protected override void Configure()
        {
            // Register source clips before Modular Avatar virtualizes animations when it is installed.
            var preprocessSeq = InPhase(BuildPhase.Resolving);
            preprocessSeq.Run("Resolve avatar references and prepare sync clips", ctx => {
                RNEBlendshapeAnimationSync[] objs = ctx.AvatarRootObject.GetComponentsInChildren<RNEBlendshapeAnimationSync>(true);
                foreach (var obj in objs)
                {
                    obj.ResolveReferences(ctx.AvatarRootTransform);
                    BlendshapeAnimationSyncProcessor.Preprocess(ctx, obj);
                }

                foreach (var constraint in ctx.AvatarRootObject.GetComponentsInChildren<RNESkinnedMeshConstraint>(true))
                {
                    constraint.ResolveReferences(ctx.AvatarRootTransform);
                }
            }).BeforePlugin("nadena.dev.modular-avatar");

            var applySeq = InPhase(BuildPhase.Transforming);
            // Work on the merged FX controller in projects that use Modular Avatar.
            applySeq.AfterPlugin("nadena.dev.modular-avatar");
            applySeq.WithRequiredExtension(typeof(AnimatorServicesContext), s =>
            {
                s.Run("Sync blend shape animations", ctx => {
                    RNEBlendshapeAnimationSync[] objs = ctx.AvatarRootObject.GetComponentsInChildren<RNEBlendshapeAnimationSync>(true);
                    var constraints = ctx.AvatarRootObject.GetComponentsInChildren<RNESkinnedMeshConstraint>(true);
                    BlendshapeAnimationSyncProcessor.Apply(ctx, objs, constraints);
                }).PreviewingWith(new BlendShapeAnimationSyncPreview(), new SkinnedMeshConstraintPreview());
            });
        }
    }
}
