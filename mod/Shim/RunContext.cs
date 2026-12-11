using System;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireHost.Driver;

// The members of the host's RunContext / EpisodeCounters that the encoder (HostSrc, unmodified) reads, implemented for
// the real client (solo and 2-4P multiplayer).

/// <summary>Public win history (obs O3, GLOBAL 44-48): the host counts CombatManager.CombatWon; see SpireAdvisor.Game.WinHistory.</summary>
public sealed class EpisodeCounters
{
    public long CombatsWon;
    public int ElitesWon;
    public int BossesWon;
    public int LastWonRoomType = -1;
    public int LastWonTotalFloor = -1;
}

public sealed class RunContext
{
    public RunContext(RunState run, EpisodeCounters counters)
    {
        Run = run;
        Counters = counters;
    }

    public RunState Run { get; }

    public RunManager RunManager => RunManager.Instance;

    public EpisodeCounters Counters { get; }

    /// <summary>Public draw-pile position knowledge maintained by read-only Harmony hooks (DrawKnowledgeTracker).</summary>
    public DrawPileKnowledge DrawKnowledge { get; } = new DrawPileKnowledge();

    public bool IntentPerformed(Creature enemy) => SpireAdvisor.Game.IntentTracker.IntentPerformed(enemy);

    /// <summary>Local/team potion queue check.</summary>
    public bool IsPotionQueued(PotionModel potion) => potion.IsQueued;

    /// <summary>Multi-seat erratum H5 (GLOBAL 52-55): best public screen kind for seat s.</summary>
    public DecisionKind SeatScreen(int seat)
    {
        try
        {
            if (seat < 0 || seat >= Run.Players.Count) return DecisionKind.None;
            if (CombatManager.Instance != null && CombatManager.Instance.IsInProgress) return DecisionKind.Combat;
            Player p = Run.Players[seat];
            RunManager? rm = RunManager.Instance;
            if (rm?.MapSelectionSynchronizer?.GetVote(p).HasValue == true) return DecisionKind.Map;
            return Run.CurrentRoom switch
            {
                RestSiteRoom => DecisionKind.Rest,
                MerchantRoom => DecisionKind.Shop,
                TreasureRoom => DecisionKind.Treasure,
                EventRoom => DecisionKind.Event,
                CombatRoom => DecisionKind.Reward,
                _ => DecisionKind.Map,
            };
        }
        catch
        {
            return DecisionKind.None;
        }
    }

    /// <summary>Multi-seat erratum H5 (GLOBAL 56-59): public per-seat vote/progress bits for seat s.</summary>
    public int SeatStatusBits(int seat)
    {
        try
        {
            if (seat < 0 || seat >= Run.Players.Count) return 0;
            Player p = Run.Players[seat];
            RunManager? rm = RunManager.Instance;
            int bits = 0;
            if (rm?.MapSelectionSynchronizer?.GetVote(p).HasValue == true)
            {
                bits |= (int)SeatStatus.VotedMap | (int)SeatStatus.Proceeded;
            }
            if (rm?.EventSynchronizer?.GetPlayerVote(p).HasValue == true)
            {
                bits |= (int)SeatStatus.VotedSharedPage;
            }
            if ((Run.CurrentMapPointHistoryEntry?.GetEntry(p.NetId)?.RestSiteChoices?.Count ?? 0) > 0)
            {
                bits |= (int)SeatStatus.RestDone;
            }
            return bits;
        }
        catch
        {
            return 0;
        }
    }
}
