using System;
using System.Collections.Generic;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using Shared.Plugin;
using SpaceEngineers.Game.SessionComponents;

namespace Shared.AntiClang;

// What happens to a ship whose momentum keeps being taken back: a clang drive running, or parts stuck in each other.
// Its pilot and owner are warned first. If it goes on, an EMP cuts its power wherever it is, falling or fighting, and
// again every minute for as long as it goes on.
internal static class Enforcement
{
    // Frames over which the speed taken back from a ship fades, about a minute
    private const double Fade = 3600;

    // Speed taken back (m/s) that gets a ship warned, and after the warning an EMP
    private const double Limit = 50;

    // Frames a warning or an EMP is remembered: a ship going on within them gets an EMP
    private const int Memory = 5 * 3600;

    // Frames from a warning or an EMP to the next EMP, and how long one lasts (s); it stays immune for the rest
    private const int DisruptEvery = 3600;
    private const float DisruptSeconds = 15;

    // By the ship's largest grid, which docking a smaller one or locking landing gear doesn't change
    private static readonly Dictionary<long, Record> records = new();

    // The grids of the ship being dealt with
    private static readonly List<MyCubeGrid> grids = [];

    private static readonly HashSet<long> listeners = [];
    private static readonly List<long> stale = [];

    private sealed class Record
    {
        public double Taken;
        public int Frame;

        // The last warning or EMP
        public int Acted = int.MinValue / 2;
    }

    // Speed taken back from the ship of a grid
    public static void TookBack(MyCubeGrid grid, double speed)
    {
        grids.Clear();
        MyCubeGridGroups.Static.Physical.GetGroupNodes(grid, grids);
        var largest = grid;
        foreach (var member in grids)
            if (member.BlocksCount > largest.BlocksCount)
                largest = member;

        var frame = Ledger.Frame;
        if (!records.TryGetValue(largest.EntityId, out var record))
            records[largest.EntityId] = record = new Record();

        record.Taken = Faded(record, frame) + speed;
        record.Frame = frame;
        if (record.Taken < Limit)
            return;

        switch (frame - record.Acted)
        {
            case >= Memory:
                Warn(largest, record.Taken);
                break;
            case >= DisruptEvery:
                Disrupt(largest, record.Taken);
                break;
            default:
                return;
        }

        record.Taken = 0;
        record.Acted = frame;
    }

    public static void Prune()
    {
        var frame = Ledger.Frame;
        stale.Clear();
        foreach (var record in records)
            if (Faded(record.Value, frame) < 0.1 && frame - record.Value.Acted >= Memory)
                stale.Add(record.Key);

        foreach (var id in stale)
            records.Remove(id);
    }

    private static double Faded(Record record, int frame) => record.Taken * Math.Exp((record.Frame - frame) / Fade);

    private static void Warn(MyCubeGrid largest, double taken)
    {
        Send(
            largest,
            $"{largest.DisplayName} gained {taken:F0} m/s in the last minute that no thruster or other force explains, so it was taken back. Parts pushing into each other do this, as in a clang drive. If it goes on, an EMP cuts its power, and again every minute after."
        );
        Common.Logger.Info($"Warned about {Ledger.Describe(largest)}: {taken:F1} m/s taken back in about a minute");
    }

    private static void Disrupt(MyCubeGrid largest, double taken)
    {
        if (MySession.Static.GetComponent<MyEmpDisruptionSystem>() is not { } emp)
            return;

        foreach (var grid in grids)
            emp.Disrupt(grid, DisruptSeconds, DisruptEvery / 60f - DisruptSeconds);

        Send(
            largest,
            $"{largest.DisplayName} keeps gaining speed from nothing: an EMP cuts its power for {DisruptSeconds:F0} s, and again every minute while it goes on."
        );
        Common.Logger.Info($"EMP on {Ledger.Describe(largest)}: {taken:F1} m/s taken back since the last warning or EMP");
    }

    // To whoever controls the ship, and to its owner
    private static void Send(MyCubeGrid largest, string message)
    {
        var players = MySession.Static.Players;
        listeners.Clear();
        foreach (var grid in grids)
            foreach (var controller in grid.GetFatBlocks<MyShipController>())
                if (players.GetControllingPlayer(controller) is { } player)
                    listeners.Add(player.Identity.IdentityId);

        if (largest.BigOwners.Count > 0)
            listeners.Add(largest.BigOwners[0]);

        foreach (var identity in listeners)
            if (!players.IdentityIsNpc(identity))
                MyVisualScriptLogicProvider.SendChatMessage(message, "Physics", identity, "Red");
    }
}
