#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Havok;
using Sandbox.Engine.Physics;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Shared.Plugin;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Groups;
using VRageMath;

namespace Shared.AntiClang;

// Takes back the momentum the physics engine makes from nothing.
//
// Code changing a body's velocity, thrusters, mods, explosions, is recorded as it happens. Whatever else changed the
// velocity of a dynamic grid or a floating object came from the physics step: contacts and constraints, which only move
// momentum between bodies, and the few things that make or destroy it.
//
// A ship whose momentum changed that way is looked at together with the bodies around it, its cluster, so momentum moved
// between them cancels out. What is left was made or destroyed. Destroyed is harmless: Havok's speed cap, bodies falling
// asleep, the collision code braking ships. Made is a clang drive, unless a static grid or a voxel is near, which push
// ships for real, wheels drive on them, or a body not followed here, a character, a missile, could have given it.
//
// Made momentum is taken back from every body of the cluster alike. That keeps how they move against each other, and
// turns the push that made it into one that conserves momentum.
internal static class Ledger
{
    // A cluster's speed change (m/s) below this in a step is rounding
    private const double Floor = 1e-3;

    // Bodies this far (m) from a ship, beyond what they move in a step, may have touched it
    private const float Margin = 1f;

    // What a body not followed here may push with besides hitting: its weight in strong gravity, a jetpack (m/s²)
    private const double Shove = 50;

    public static int Frame { get; private set; }

    // Running on the logical server
    private static bool active;

    private static bool failed;

    // A velocity change made inside another one, a force capping the speed it gave, is part of the outer one
    [ThreadStatic]
    private static int depth;

    // Gone with their bodies
    private static readonly ConditionalWeakTable<MyPhysicsBody, Account> accounts = new();

    // This step's ships, by physical group or floating object
    private static readonly Dictionary<object, Ship> ships = new();

    // The cluster being settled, and what was found around it
    private static readonly List<Ship> cluster = [];
    private static readonly HashSet<MyEntity> strangers = [];
    private static readonly List<HkBodyCollision> hits = [];
    private static bool grounded;
    private static double allowance;

    private static int tookBack;
    private static double tookBackMost;
    private static string? tookBackWhere;

    // The velocity a body would have if only code had changed it since the step it was last sampled
    private sealed class Account
    {
        public Vector3 Expected;
        public int Seen = int.MinValue;
    }

    // A physical group, the grids joined by rotors, pistons, connectors and landing gear, or a floating object
    private sealed class Ship
    {
        public readonly List<MyPhysicsBody> Bodies = [];

        // One of its grids, none for a floating object
        public MyCubeGrid? Grid;

        public double Mass;
        public Vector3D Momentum;

        // The momentum code and gravity alone would have left
        public Vector3D Explained;

        // Joined to a static grid, which makes it part of the ground
        public bool Fixed;

        public bool Visited;
    }

    // Around each call changing a body's velocity: the velocity before it, if the change is to be recorded
    public static Vector3? Before(MyPhysicsBody body) =>
        depth++ == 0 && active && Follows(body) && body.RigidBody is { } rigid ? rigid.LinearVelocity : null;

    public static void After(MyPhysicsBody body, Vector3? before)
    {
        depth--;
        if (before is not { } velocity || body.RigidBody is not { } rigid)
            return;

        var account = accounts.GetValue(body, static _ => new Account());
        lock (account)
            account.Expected += rigid.LinearVelocity - velocity;
    }

    public static void AfterStep()
    {
        if (failed)
            return;

        try
        {
            active = Sync.IsServer;
            if (active)
                Step();
        }
        catch (Exception e)
        {
            Common.Logger.Critical(e, "Momentum accounting failed, it stays off until restart");
            failed = true;
            active = false;
        }
    }

    internal static string Describe(MyCubeGrid grid)
    {
        var position = grid.PositionComp.GetPosition();
        return $"'{grid.DisplayName}' ({grid.EntityId}) at {position.X:F0}, {position.Y:F0}, {position.Z:F0}";
    }

    private static void Step()
    {
        Frame++;
        Sample();

        foreach (var ship in ships.Values)
            if (ship is { Visited: false, Fixed: false } && Gains(ship.Explained, ship.Momentum - ship.Explained, ship.Mass))
                Settle(ship);

        if (Frame % 3600 == 0)
            Report();
    }

    private static bool Follows(MyPhysicsBody body) =>
        body.Entity switch
        {
            MyCubeGrid grid => !grid.IsStatic,
            MyFloatingObject => true,
            _ => false,
        };

    private static object KeyOf(MyEntity entity) =>
        entity is MyCubeGrid grid ? (object)MyCubeGridGroups.Static.Physical.GetGroup(grid) ?? grid : entity;

    // Whether momentum made from nothing speeds up bodies of this mass that code alone left with the momentum explained
    private static bool Gains(Vector3D explained, Vector3D made, double mass) =>
        made.Length() >= Floor * mass && (explained + made).LengthSquared() > explained.LengthSquared();

    private static void Sample()
    {
        ships.Clear();
        var step = MyFakes.SIMULATION_SPEED / 60f;
        foreach (var entity in MyEntities.GetEntities())
        {
            if (
                entity.Physics is not MyPhysicsBody { Enabled: true } body
                || !Follows(body)
                || body.RigidBody is not { InWorld: true } rigid
            )
                continue;

            var velocity = rigid.LinearVelocity;
            var explained = velocity;
            var account = accounts.GetValue(body, static _ => new Account());
            lock (account)
            {
                // A body not sampled the step before has nothing to compare with
                if (account.Seen == Frame - 1)
                    explained = account.Expected + rigid.Gravity * step;

                account.Expected = velocity;
                account.Seen = Frame;
            }

            var key = KeyOf(entity);
            if (!ships.TryGetValue(key, out var ship))
                ships[key] = ship = new Ship
                {
                    Fixed =
                        key is MyGroups<MyCubeGrid, MyGridPhysicalGroupData>.Group group
                        && group.Nodes.Any(static node => node.NodeData.IsStatic),
                };

            double mass = rigid.Mass;
            ship.Bodies.Add(body);
            ship.Grid ??= entity as MyCubeGrid;
            ship.Mass += mass;
            ship.Momentum += mass * (Vector3D)velocity;
            ship.Explained += mass * (Vector3D)explained;
        }
    }

    // Takes back what a ship's cluster made from nothing
    private static void Settle(Ship seed)
    {
        cluster.Clear();
        strangers.Clear();
        grounded = false;
        allowance = 0;

        seed.Visited = true;
        cluster.Add(seed);
        for (var i = 0; i < cluster.Count; i++)
            foreach (var body in cluster[i].Bodies)
                Look(body);

        if (grounded)
            return;

        double mass = 0;
        Vector3D momentum = default,
            explained = default;
        foreach (var ship in cluster)
        {
            mass += ship.Mass;
            momentum += ship.Momentum;
            explained += ship.Explained;
        }

        var made = momentum - explained;
        var size = made.Length();
        if (size <= allowance)
            return;

        made *= (size - allowance) / size;
        if (!Gains(explained, made, mass))
            return;

        var back = (Vector3)(-made / mass);
        foreach (var ship in cluster)
            foreach (var body in ship.Bodies)
                body.LinearVelocity += back;

        Record(back.Length());
    }

    // Adds the ships near a body to the cluster, and notes what is fixed and what is not followed here
    private static void Look(MyPhysicsBody body)
    {
        var entity = (MyEntity)body.Entity;
        var rigid = body.RigidBody;
        var velocity = (Vector3D)rigid.LinearVelocity;
        var step = MyFakes.SIMULATION_SPEED / 60f;

        // Another body moves up to the speed cap, toward this one at worst
        var reach = Margin + (float)((velocity.Length() + rigid.MaxLinearVelocity) * step);
        var box = entity.PositionComp.LocalAABB;
        var matrix = entity.PositionComp.WorldMatrixRef;
        var half = box.HalfExtents + reach;
        var center = Vector3D.Transform(box.Center, ref matrix);
        var rotation = Quaternion.CreateFromRotationMatrix(in matrix);

        hits.Clear();
        MyPhysics.GetPenetrationsBox(ref half, ref center, ref rotation, hits, rigid.Layer);
        foreach (var hit in hits)
        {
            var other = hit.Body.GetBody();
            if (other == null || other.IsPhantom || (other.Flags & RigidBodyFlag.RBF_DISABLE_COLLISION_RESPONSE) != 0)
                continue;

            if (other.Entity?.GetTopMostParent() is not MyEntity top)
                continue;

            if (ships.TryGetValue(KeyOf(top), out var ship))
            {
                if (ship.Fixed)
                {
                    grounded = true;
                }
                else if (!ship.Visited)
                {
                    ship.Visited = true;
                    cluster.Add(ship);
                }
            }
            else if (hit.Body.IsFixedOrKeyframed || top.Physics is { IsStatic: true })
            {
                grounded = true;
            }
            else if (strangers.Add(top) && top.Physics is { } physics)
            {
                // Bouncing off at most doubles its momentum against the ship
                var against = ((Vector3D)physics.LinearVelocity - velocity).Length();
                allowance += physics.Mass * (2 * against + Shove * step);
            }
        }
    }

    private static void Record(double speed)
    {
        MyCubeGrid? owner = null;
        var owners = 0;
        foreach (var ship in cluster)
        {
            if (ship.Grid == null)
                continue;

            owner = ship.Grid;
            owners++;
        }

        tookBack++;
        if (owner == null)
            return;

        if (speed > tookBackMost)
        {
            tookBackMost = speed;
            tookBackWhere = Describe(owner);
        }

        // With two ships in the cluster either may have pushed the other
        if (owners == 1)
            Enforcement.TookBack(owner, speed);
    }

    private static void Report()
    {
        if (tookBack > 0)
            Common.Logger.Info(
                $"Took back momentum made from nothing {tookBack} times in the last minute, at most {tookBackMost:F3} m/s at once, on {tookBackWhere}"
            );

        tookBack = 0;
        tookBackMost = 0;
        tookBackWhere = null;
        Enforcement.Prune();
    }
}
