using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuPhysics.Trees;
using BepuUtilities;
using BepuUtilities.Memory;

namespace Yeti.Physics3D;

/// <summary>Per-collidable data the callbacks read (possibly from worker threads). Indexed by Bepu handle.</summary>
internal struct ColliderInfo
{
    public int Serial; // unique per created collidable, never reused (Bepu reuses handles immediately)
    public uint Category;
    public uint Mask;
    public int Group; // nonzero: never collides with the same group (a ragdoll's limbs)
    public float Friction;
    public float Restitution;
    public bool IsTrigger;
    public float GravityScale;
    public float LinearDamping;
    public float AngularDamping;
}

/// <summary>A touching (or overlapping, for triggers) pair seen during a step.</summary>
internal struct PairInfo
{
    public int SerialA; // the trigger, for trigger pairs
    public int SerialB;
    public CollidableReference A;
    public CollidableReference B;
    public Vector3 Normal; // from A to B
    public bool Trigger;
    public bool Separated; // tested this step and found apart (only recorded for previously touching pairs)

    public readonly ulong Key =>
        SerialA < SerialB ? ((ulong)(uint)SerialA << 32) | (uint)SerialB : ((ulong)(uint)SerialB << 32) | (uint)SerialA;
}

/// <summary>State shared by the Bepu callbacks and <see cref="PhysicsWorld3D"/>.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "PhysicsWorld3D owns the state and disposes Info in its Dispose.")]
internal sealed class BepuState
{
    /// <summary>A solid pair starts touching when its separation drops to this (meters). <see cref="Physics3DConfig.ContactBeginDistance"/>.</summary>
    public float BeginSlop = 0.005f;

    /// <summary>
    /// A touching solid pair keeps touching until its separation exceeds this (meters). The hysteresis stops the small
    /// hop of a soft contact settling after impact from reporting End/Begin flicker. <see cref="Physics3DConfig.ContactEndDistance"/>.
    /// </summary>
    public float StaySlop = 0.05f;

    public CombineMode3D FrictionCombine = CombineMode3D.GeometricMean;
    public CombineMode3D RestitutionCombine = CombineMode3D.Maximum;
    public float ContactFrequency = 30f;
    public float ContactDampingRatio = 1f;
    public float MaxRecoveryVelocity = 2f;

    /// <summary>Serial pairs joined by a joint that doesn't collide them (value: how many such joints). Read during the step.</summary>
    public readonly Dictionary<ulong, int> NoCollide = new();

    /// <summary>The game's extra contact filter and the world that resolves serials to entities for it.</summary>
    public ContactFilter3D? Filter;
    public PhysicsWorld3D? World;

    public static ulong PairKey(int serialA, int serialB) =>
        serialA < serialB ? ((ulong)(uint)serialA << 32) | (uint)serialB : ((ulong)(uint)serialB << 32) | (uint)serialA;

    public static float Combine(CombineMode3D mode, float a, float b) => mode switch
    {
        CombineMode3D.Average => (a + b) * 0.5f,
        CombineMode3D.Minimum => MathF.Min(a, b),
        CombineMode3D.Maximum => MathF.Max(a, b),
        CombineMode3D.Multiply => a * b,
        _ => MathF.Sqrt(MathF.Max(a, 0f) * MathF.Max(b, 0f)),
    };

    public readonly CollidableProperty<ColliderInfo> Info;
    public readonly List<PairInfo>[] WorkerPairs;
    public Simulation Simulation = null!;
    public Vector3 Gravity;

    /// <summary>Pairs touching after the previous step. Only read during a step (safe from worker threads).</summary>
    public Dictionary<ulong, PairInfo> Touching = new();

    public BepuState(BufferPool pool, int workerCount, Vector3 gravity)
    {
        Info = new CollidableProperty<ColliderInfo>(pool);
        WorkerPairs = new List<PairInfo>[workerCount];
        for (var i = 0; i < workerCount; i++)
            WorkerPairs[i] = new List<PairInfo>(64);
        Gravity = gravity;
    }
}

/// <summary>Filtering, materials, triggers and touch tracking.</summary>
internal struct NarrowPhaseCallbacks(BepuState state) : INarrowPhaseCallbacks
{
    public readonly void Initialize(Simulation simulation)
    {
        state.Simulation = simulation;
        state.Info.Initialize(simulation);
    }

    public readonly bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b, ref float speculativeMargin)
    {
        ref var ia = ref state.Info[a];
        ref var ib = ref state.Info[b];
        if ((ia.Category & ib.Mask) == 0 || (ib.Category & ia.Mask) == 0)
            return false;
        if (ia.IsTrigger || ib.IsTrigger)
            return !(ia.IsTrigger && ib.IsTrigger); // triggers don't detect triggers
        if (a.Mobility != CollidableMobility.Dynamic && b.Mobility != CollidableMobility.Dynamic)
            return false;
        if (ia.Group != 0 && ia.Group == ib.Group)
            return false; // one ragdoll (or compound) whose parts don't collide with each other
        if (state.NoCollide.Count > 0 && state.NoCollide.ContainsKey(BepuState.PairKey(ia.Serial, ib.Serial)))
            return false; // joined by a joint that doesn't collide its bodies
        if (state.Filter is { } filter && state.World!.TryGetSerialEntityForFilter(ia.Serial, out var ea)
            && state.World.TryGetSerialEntityForFilter(ib.Serial, out var eb) && !filter(ea, eb))
            return false;
        // Bounce comes from the contact spring pushing out of penetration; speculative contacts would prevent the
        // penetration, so bouncy pairs only get contacts once they actually touch.
        // The pair's combined restitution decides, as in ConfigureContactManifold: a bouncy collider on a pair that
        // combines to 0 must not lose its speculative contacts (it would sink in and pop out).
        if (BepuState.Combine(state.RestitutionCombine, ia.Restitution, ib.Restitution) > 0f)
            speculativeMargin = 0f;
        return true;
    }

    public readonly bool AllowContactGeneration(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB) => true;

    public readonly bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold, out PairMaterialProperties pairMaterial)
        where TManifold : unmanaged, IContactManifold<TManifold>
    {
        ref var ia = ref state.Info[pair.A];
        ref var ib = ref state.Info[pair.B];
        var maxDepth = float.MinValue;
        for (var i = 0; i < manifold.Count; i++)
            maxDepth = MathF.Max(maxDepth, manifold.GetDepth(i));

        if (ia.IsTrigger || ib.IsTrigger)
        {
            pairMaterial = default;
            if (manifold.Count > 0 && maxDepth >= 0f)
            {
                var aIsTrigger = ia.IsTrigger;
                state.WorkerPairs[workerIndex].Add(new PairInfo
                {
                    SerialA = aIsTrigger ? ia.Serial : ib.Serial,
                    SerialB = aIsTrigger ? ib.Serial : ia.Serial,
                    A = aIsTrigger ? pair.A : pair.B,
                    B = aIsTrigger ? pair.B : pair.A,
                    Trigger = true,
                });
            }
            return false; // overlap only, no response
        }

        // Physics3DConfig.FrictionCombine/RestitutionCombine (geometric mean and max by default, like Box2D).
        var restitution = BepuState.Combine(state.RestitutionCombine, ia.Restitution, ib.Restitution);
        pairMaterial.FrictionCoefficient = MathF.Max(BepuState.Combine(state.FrictionCombine, ia.Friction, ib.Friction), 0f);
        // Bepu has no restitution coefficient. Approximate it: bouncy pairs penetrate (no speculative margin, see
        // AllowContactGeneration) and an underdamped contact spring with no recovery-speed cap pushes them back out.
        var r = Math.Clamp(restitution, 0f, 1f);
        if (r > 0f)
        {
            pairMaterial.MaximumRecoveryVelocity = float.MaxValue;
            pairMaterial.SpringSettings = new SpringSettings(state.ContactFrequency, 1f - r);
        }
        else
        {
            pairMaterial.MaximumRecoveryVelocity = state.MaxRecoveryVelocity;
            pairMaterial.SpringSettings = new SpringSettings(state.ContactFrequency, state.ContactDampingRatio);
        }

        var serialA = ia.Serial;
        var serialB = ib.Serial;
        var key = serialA < serialB ? ((ulong)(uint)serialA << 32) | (uint)serialB : ((ulong)(uint)serialB << 32) | (uint)serialA;
        var wasTouching = state.Touching.ContainsKey(key);
        var touching = manifold.Count > 0 && maxDepth >= -(wasTouching ? state.StaySlop : state.BeginSlop);
        if (touching || wasTouching)
        {
            // A previously touching pair is recorded even when apart, so the step knows it was tested.
            state.WorkerPairs[workerIndex].Add(new PairInfo
            {
                SerialA = ia.Serial,
                SerialB = ib.Serial,
                A = pair.A,
                B = pair.B,
                Normal = touching ? -manifold.GetNormal(0) : default, // Bepu's normal points from B to A
                Separated = !touching,
            });
        }
        return true;
    }

    public readonly bool ConfigureContactManifold(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB, ref ConvexContactManifold manifold) => true;

    public readonly void Dispose() { }
}

/// <summary>Gravity (scaled per body) and Box-style velocity damping.</summary>
internal struct PoseIntegratorCallbacks(BepuState state) : IPoseIntegratorCallbacks
{
    private Vector3Wide _gravity;

    public readonly AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;
    public readonly bool AllowSubstepsForUnconstrainedBodies => false;
    public readonly bool IntegrateVelocityForKinematics => false;

    public readonly void Initialize(Simulation simulation) { }

    public void PrepareForIntegration(float dt) => _gravity = Vector3Wide.Broadcast(state.Gravity);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void IntegrateVelocity(Vector<int> bodyIndices, Vector3Wide position, QuaternionWide orientation,
        BodyInertiaWide localInertia, Vector<int> integrationMask, int workerIndex, Vector<float> dt, ref BodyVelocityWide velocity)
    {
        Span<float> gravityScale = stackalloc float[Vector<float>.Count];
        Span<float> linearDamping = stackalloc float[Vector<float>.Count];
        Span<float> angularDamping = stackalloc float[Vector<float>.Count];
        var handles = state.Simulation.Bodies.ActiveSet.IndexToHandle;
        for (var lane = 0; lane < Vector<float>.Count; lane++)
        {
            if (integrationMask[lane] == 0 || bodyIndices[lane] < 0)
            {
                gravityScale[lane] = 0f;
                linearDamping[lane] = 0f;
                angularDamping[lane] = 0f;
                continue;
            }
            ref var info = ref state.Info[handles[bodyIndices[lane]]];
            gravityScale[lane] = info.GravityScale;
            linearDamping[lane] = MathF.Max(info.LinearDamping, 0f);
            angularDamping[lane] = MathF.Max(info.AngularDamping, 0f);
        }
        var g = new Vector<float>(gravityScale) * dt;
        var one = Vector<float>.One;
        var linearFactor = one / (one + dt * new Vector<float>(linearDamping));
        var angularFactor = one / (one + dt * new Vector<float>(angularDamping));

        velocity.Linear.X = (velocity.Linear.X + _gravity.X * g) * linearFactor;
        velocity.Linear.Y = (velocity.Linear.Y + _gravity.Y * g) * linearFactor;
        velocity.Linear.Z = (velocity.Linear.Z + _gravity.Z * g) * linearFactor;
        velocity.Angular.X *= angularFactor;
        velocity.Angular.Y *= angularFactor;
        velocity.Angular.Z *= angularFactor;
    }
}

/// <summary>Closest-hit ray handler that filters by category and skips triggers unless asked to include them.</summary>
internal struct ClosestRayHandler(BepuState state, uint mask, bool includeTriggers) : IRayHitHandler
{
    public bool Hit;
    public float T;
    public Vector3 Normal;
    public CollidableReference Collidable;

    public readonly bool AllowTest(CollidableReference collidable)
    {
        ref var info = ref state.Info[collidable];
        return (includeTriggers || !info.IsTrigger) && (info.Category & mask) != 0;
    }

    public readonly bool AllowTest(CollidableReference collidable, int childIndex) => true;

    public void OnRayHit(in RayData ray, ref float maximumT, float t, Vector3 normal, CollidableReference collidable, int childIndex)
    {
        if (t <= 0f || t >= maximumT) return; // a ray starting inside a collider doesn't hit it
        maximumT = t;
        Hit = true;
        T = t;
        Normal = normal;
        Collidable = collidable;
    }
}

/// <summary>Collects broad-phase candidates whose bounding boxes overlap a query box.</summary>
internal struct CandidateCollector(List<CollidableReference> target) : IBreakableForEach<CollidableReference>
{
    public readonly bool LoopBody(CollidableReference collidable)
    {
        target.Add(collidable);
        return true;
    }
}

/// <summary>Marks the pairs of an overlap query whose exact shapes touch.</summary>
internal struct OverlapTestCallbacks(bool[] hits) : ICollisionCallbacks
{
    public readonly void OnPairCompleted<TManifold>(int pairId, ref TManifold manifold) where TManifold : unmanaged, IContactManifold<TManifold>
    {
        for (var i = 0; i < manifold.Count; i++)
        {
            if (manifold.GetDepth(i) >= 0f)
            {
                hits[pairId] = true;
                return;
            }
        }
    }

    public readonly void OnChildPairCompleted(int pairId, int childA, int childB, ref ConvexContactManifold manifold) { }

    public readonly bool AllowCollisionTesting(int pairId, int childA, int childB) => true;
}
