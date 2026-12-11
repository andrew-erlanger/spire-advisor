using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;
using SpireHost.Driver.Combat;

namespace SpireAdvisor.Decisions;

// The legal-action enumeration of every non-CARD_SELECT decision kind, single seat, ported from SpireHost:
// each method cites its source. The enumeration reads game state only; what the host keeps as
// its own bookkeeping (rest successes, treasure page, reward set, card reward screen) is read from the real UI or the
// run's public history instead.

public static class CombatDecision
{
    private static readonly HookCache s_hooks = new HookCache();

    /// <summary>SpireHost.Driver.Combat/CombatHandler.cs Enumerate (single seat): Ready, or the engine-wide reason.</summary>
    public static NotReady Enumerate(CombatManager cm, RunManager rm, RunState run, Player player, int mySeat, CombatContext info, Decision d)
    {
        NotReady engine = CombatReadiness.Engine(cm, rm, out CombatState? state);
        if (engine != NotReady.Ready)
        {
            return engine;
        }
        if (state == null)
        {
            return NotReady.NoCombat;
        }
        info.State = state;
        List<Creature> allies = state._allies;
        List<Creature> enemies = state._enemies;
        info.Creatures.Clear();
        info.Hittable.Clear();
        info.AllyCount = allies.Count;
        for (int i = 0; i < allies.Count; i++)
        {
            info.Creatures.Add(allies[i]);
            info.Hittable.Add(0);
        }
        for (int i = 0; i < enemies.Count; i++)
        {
            info.Creatures.Add(enemies[i]);
            info.Hittable.Add(0);
        }
        s_hooks.Begin(state);
        try
        {
            CombatSeatInfo? localSlot = null;
            NotReady localWhy = NotReady.Ready;
            for (int s = 0; s < run.Players.Count; s++)
            {
                Player p = run.Players[s];
                CombatSeatInfo slot = info.SeatSlot(s, p);
                if (s == mySeat)
                {
                    localSlot = slot;
                    localWhy = CombatReadiness.Seat(cm, rm, p, true);
                    slot.State = localWhy;
                    slot.ReadyToEndTurn = localWhy == NotReady.ReadyToEndTurn || cm.IsPlayerReadyToEndTurn(p);
                }
                else
                {
                    bool ended = cm.IsPlayerReadyToEndTurn(p);
                    slot.ReadyToEndTurn = ended;
                    slot.State = ended ? NotReady.ReadyToEndTurn : NotReady.Ready;
                }
            }
            if (localSlot == null || localWhy != NotReady.Ready)
            {
                return localSlot == null ? NotReady.NoCombat : localWhy;
            }
            int actingSeats = 0;
            int beforeLocal = d.Actions.Count;
            EnumerateSeat(rm, info, localSlot, d);
            if (d.Actions.Count > beforeLocal) actingSeats++;
            // In multiplayer, also enumerate ready teammates legal actions (for joint scoring / HOLD detection ONLY;
            // HUD, Highlighter, F9 Assist, and F10 AutoPlay strictly filter to mySeat).
            if (run.Players.Count > 1)
            {
                for (int s = 0; s < run.Players.Count; s++)
                {
                    if (s == mySeat) continue;
                    Player ally = run.Players[s];
                    CombatSeatInfo allySlot = info.SeatSlot(s, ally);
                    if (!allySlot.ReadyToEndTurn && ally.Creature.IsAlive && ally.PlayerCombatState != null)
                    {
                        int beforeAlly = d.Actions.Count;
                        try
                        {
                            EnumerateSeat(rm, info, allySlot, d);
                            if (d.Actions.Count > beforeAlly) actingSeats++;
                        }
                        catch
                        {
                            // Fail-safe: never let a remote seat preview error block local combat advice
                        }
                    }
                }
            }
            d.ActingSeat = actingSeats > 1 ? -1 : mySeat;
        }
        finally
        {
            s_hooks.End();
        }
        return NotReady.Ready;
    }

    private static void EnumerateSeat(RunManager rm, CombatContext info, CombatSeatInfo seat, Decision d)
    {
        int s = seat.Seat;
        Player player = seat.Player;
        Creature self = player.Creature;
        List<Creature> creatures = info.Creatures;
        int allyCount = info.AllyCount;
        IReadOnlyList<CardModel> hand = player.PlayerCombatState!.Hand.Cards;
        for (int i = 0; i < hand.Count; i++)
        {
            CardModel card = hand[i];
            bool playable = s_hooks.CanPlay(card, out UnplayableReason reason, out AbstractModel? preventer);
            seat.HandPlayable.Add(playable);
            seat.HandReason.Add(reason);
            seat.HandPreventer.Add(preventer);
            if (!playable)
            {
                continue;
            }
            GameRef source = GameRef.OfCard(card, i);
            switch (card.TargetType)
            {
                case TargetType.AnyEnemy:
                    for (int c = allyCount; c < creatures.Count; c++)
                    {
                        Creature target = creatures[c];
                        if (card.IsValidTarget(target) && IsHittable(info, c))
                        {
                            d.Add(Verb.PlayCard, s, source, GameRef.OfCreature(target, c));
                        }
                    }
                    break;
                case TargetType.AnyAlly:
                    for (int c = 0; c < allyCount; c++)
                    {
                        Creature target = creatures[c];
                        if (target.IsPlayer && !ReferenceEquals(target, self) && card.IsValidTarget(target) && IsHittable(info, c))
                        {
                            d.Add(Verb.PlayCard, s, source, GameRef.OfCreature(target, c));
                        }
                    }
                    break;
                default:
                    if (card.IsValidTarget(null))
                    {
                        d.Add(Verb.PlayCard, s, source);
                    }
                    break;
            }
        }
        IReadOnlyList<PotionModel?> slots = player.PotionSlots;
#if STS2_V0111
        bool beltOpen = player.CanUseOrRemovePotions;
#else
        bool beltOpen = player.CanUseOrRemovePotions && !rm.IsPotionUseLocked;
#endif
        for (int i = 0; i < slots.Count; i++)
        {
            PotionModel? potion = slots[i];
            bool usable = false;
            bool discardable = false;
            if (potion != null && beltOpen && !potion.IsQueued)
            {
                discardable = true;
                GameRef slot = GameRef.OfPotionSlot(player, i);
                d.Add(Verb.DiscardPotion, s, slot);
                PotionUsage usage = potion.Usage;
                if ((usage == PotionUsage.CombatOnly || usage == PotionUsage.AnyTime) && potion.PassesCustomUsabilityCheck)
                {
                    int before = d.Actions.Count;
                    AddPotionUses(info, d, s, player, potion, slot);
                    usable = d.Actions.Count > before;
                }
            }
            seat.PotionUsable.Add(usable);
            seat.PotionDiscardable.Add(discardable);
        }
        d.Add(Verb.EndTurn, s);
    }

    private static void AddPotionUses(CombatContext info, Decision d, int s, Player player, PotionModel potion, GameRef slot)
    {
        Creature self = player.Creature;
        List<Creature> creatures = info.Creatures;
        int allyCount = info.AllyCount;
        switch (potion.TargetType)
        {
            case TargetType.AnyEnemy:
                for (int c = allyCount; c < creatures.Count; c++)
                {
                    Creature target = creatures[c];
                    if (potion.IsValidTarget(target) && IsHittable(info, c))
                    {
                        d.Add(Verb.UsePotion, s, slot, GameRef.OfCreature(target, c));
                    }
                }
                break;
            case TargetType.AnyPlayer:
                if (potion.CanThrowAtAlly())
                {
                    for (int c = 0; c < allyCount; c++)
                    {
                        Creature target = creatures[c];
                        if (target.IsPlayer && potion.IsValidTarget(target))
                        {
                            d.Add(Verb.UsePotion, s, slot, GameRef.OfCreature(target, c));
                        }
                    }
                }
                else if (potion.IsValidTarget(self))
                {
                    d.Add(Verb.UsePotion, s, slot, GameRef.OfCreature(self, IndexOf(creatures, self)));
                }
                break;
            case TargetType.Self:
                if (potion.IsValidTarget(self))
                {
                    d.Add(Verb.UsePotion, s, slot, GameRef.OfCreature(self, IndexOf(creatures, self)));
                }
                break;
            case TargetType.AnyAlly:
            case TargetType.TargetedNoCreature:
                break;
            default:
                if (potion.IsValidTarget(null))
                {
                    d.Add(Verb.UsePotion, s, slot);
                }
                break;
        }
    }

    private static bool IsHittable(CombatContext info, int index)
    {
        byte v = info.Hittable[index];
        if (v == 0)
        {
            v = s_hooks.IsHittable(info.Creatures[index]) ? (byte)1 : (byte)2;
            info.Hittable[index] = v;
        }
        return v == 1;
    }

    private static int IndexOf(List<Creature> creatures, Creature creature)
    {
        for (int i = 0; i < creatures.Count; i++)
        {
            if (ReferenceEquals(creatures[i], creature))
            {
                return i;
            }
        }
        return -1;
    }
}

public static class RoomDecisions
{
    /// <summary>SpireHost.Driver/MapHandler.cs Step (single seat). False when nothing is travelable.</summary>
    public static bool Map(RunManager rm, RunState run, int seat, MapContext context, Decision d)
    {
        ActMap map = run.Map;
        List<MapPoint> travelable = context.Travelable;
        travelable.Clear();
        context.Map = map;
        context.SeatVotes.Clear();
        if (!Hook.ShouldProceedToNextMapPoint(run))
        {
            return false;
        }
        IReadOnlyList<MapCoord> visited = run.VisitedMapCoords;
        if (visited.Count == 0)
        {
            travelable.Add(map.StartingMapPoint);
        }
        else
        {
            MapCoord last = visited[visited.Count - 1];
            if (map.SecondBossMapPoint != null && last == map.BossMapPoint.coord)
            {
                travelable.Add(map.SecondBossMapPoint);
            }
            else if (last.row == map.GetRowCount() - 1)
            {
                travelable.Add(map.BossMapPoint);
            }
            else
            {
                MapPoint? point = map.GetPoint(last);
                if (point == null)
                {
                    travelable.Add(map.StartingMapPoint);
                }
                else
                {
                    foreach (MapPoint next in MapTravel.GetTravelablePointsFrom(run, point))
                    {
                        travelable.Add(next);
                    }
                }
            }
        }
        if (travelable.Count == 0)
        {
            return false;
        }
        travelable.Sort(static (a, b) => a.coord.row != b.coord.row ? a.coord.row.CompareTo(b.coord.row) : a.coord.col.CompareTo(b.coord.col));
        if (run.Players.Count > 1)
        {
            for (int s = 0; s < run.Players.Count; s++)
            {
                var vote = rm.MapSelectionSynchronizer.GetVote(run.Players[s]);
                context.SeatVotes.Add(vote.HasValue ? map.GetPoint(vote.Value.coord) : null);
            }
        }
        d.Reset(DecisionKind.Map, null, actingSeat: seat, context: context);
        for (int i = 0; i < travelable.Count; i++)
        {
            d.Add(Verb.Travel, seat, GameRef.OfMapPoint(travelable[i]));
        }
        return true;
    }

    /// <summary>SpireHost.Driver.Rooms/Rewards.cs RewardFrame.Build (the set and terminal flag of the open NRewardsScreen).</summary>
    public static void Reward(RunState run, RewardsSet set, int seat, RewardContext context, Decision d)
    {
        Player player = set.Player;
        d.Reset(DecisionKind.Reward, null, actingSeat: seat, context: context);
        List<Reward> rewards = set.Rewards;
        bool anyUntaken = false;
        for (int i = 0; i < rewards.Count; i++)
        {
            Reward r = rewards[i];
            if (r.SuccessfullySelected)
            {
                continue;
            }
            anyUntaken = true;
            if (r is LinkedRewardSet || r.ParentRewardSet != null)
            {
                // BaseLib and other content mods may add CustomLinkedRewardSet; skip gracefully instead of crashing the reward screen.
                continue;
            }
            if (!IsTakeEffective(r, player, run))
            {
                continue;
            }
            d.Add(Verb.ChooseOption, seat, GameRef.OfReward(r, i), flags: r is GoldReward ? ActionFlags.AutoGold : ActionFlags.None);
        }
        bool skipDisallowed = set.DisallowSkipping && anyUntaken;
        if (!skipDisallowed && Hook.ShouldProceedToNextMapPoint(run))
        {
            d.Add(Verb.Proceed, seat);
        }
    }

    /// <summary>Rewards.cs RewardFrame.IsTakeEffective.</summary>
    public static bool IsTakeEffective(Reward r, Player player, RunState run)
    {
        switch (r)
        {
            case PotionReward pr:
                return !(!player.HasOpenPotionSlots && pr.Potion != null && Hook.ShouldProcurePotion(run, player.Creature.CombatState, pr.Potion, player));
#if !STS2_V0111
            case CardUpgradeReward:
                return AnyDeckCard(player, upgradable: true);
#endif
            case CardRemovalReward:
                return AnyDeckCard(player, upgradable: false);
            default:
                return true;
        }
    }

    public static bool AnyDeckCard(Player player, bool upgradable)
    {
        IReadOnlyList<CardModel> deck = player.Deck.Cards;
        for (int i = 0; i < deck.Count; i++)
        {
            if (upgradable ? deck[i].IsUpgradable : deck[i].IsRemovable)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Rewards.cs CardRewardSelector.GetSelectedCardReward: one holder per card, one button per alternative. The open
    /// NCardRewardSelectionScreen holds the cards and the alternatives it shows (RefreshOptions regenerates them after a
    /// reroll, so a REROLL that is no longer generated is not among them - the host filters the same).
    /// </summary>
    public static void CardReward(CardReward reward, int seat, IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> shown,
        CardRewardContext context, List<CardRewardAlternative> exposed, Decision d)
    {
        exposed.Clear();
        for (int k = 0; k < shown.Count; k++)
        {
            CardRewardAlternative alt = shown[k];
            if (alt.OptionId == "REROLL" && !reward.CanReroll)
            {
                continue;
            }
            exposed.Add(alt);
        }
        context.Reward = reward;
        context.Options = options;
        context.Alternatives = exposed;
        d.Reset(DecisionKind.CardReward, null, actingSeat: seat, context: context);
        for (int i = 0; i < options.Count; i++)
        {
            d.Add(Verb.PickOfferCard, seat, GameRef.OfCard(options[i].Card, i));
        }
        for (int k = 0; k < exposed.Count; k++)
        {
            d.Add(Verb.ChooseOption, seat, GameRef.OfCardRewardAlt(exposed[k], k));
        }
    }

    /// <summary>SpireHost.Driver.Rooms/Shop.cs ShopHandler.Step. Null = not askable now (LordsParasol running, purchase in flight).</summary>
    public static string? Shop(Player player, int seat, RunState run, MerchantInventory inventory, ShopContext context, Decision d)
    {
        IReadOnlyList<RelicModel> relics = player.Relics;
#if !STS2_V0111
        for (int i = 0; i < relics.Count; i++)
        {
            if (relics[i] is LordsParasol parasol && parasol.LastPurchaseEverythingTask is System.Threading.Tasks.Task t && !t.IsCompleted)
            {
                return "LordsParasol";
            }
        }
        if (inventory._purchaseInFlight)
        {
            return "purchase";
        }
#endif
        context.Inventory = inventory;
        context.FakeMerchant = false;
        d.Reset(DecisionKind.Shop, null, actingSeat: seat, context: context);
        List<MerchantEntry> entries = new List<MerchantEntry>(inventory.AllEntries);
        for (int i = 0; i < entries.Count; i++)
        {
            MerchantEntry e = entries[i];
            if (IsPurchasable(e, player, run))
            {
                d.Add(Verb.ChooseOption, seat, GameRef.OfShopEntry(e, i));
            }
        }
        d.Add(Verb.Proceed, seat);
        return null;
    }

    private static bool IsPurchasable(MerchantEntry e, Player player, RunState run)
    {
        if (!e.IsStocked || !e.EnoughGold)
        {
            return false;
        }
        switch (e)
        {
            case MerchantPotionEntry pe:
                return pe.Model != null && player.HasOpenPotionSlots && Hook.ShouldProcurePotion(run, player.Creature.CombatState, pe.Model, player);
            case MerchantCardRemovalEntry:
                return AnyDeckCard(player, upgradable: false);
            default:
                return true;
        }
    }

    /// <summary>SpireHost.Driver.Events/EventRoomHandler.cs ShopStep (FakeMerchant before its fight).</summary>
    public static void FakeMerchantShop(FakeMerchant fm, int seat, ShopContext context, Decision d)
    {
        MerchantInventory inventory = fm.Inventory ?? throw new InvalidOperationException("FakeMerchant has no inventory");
        context.Inventory = inventory;
        context.FakeMerchant = true;
        d.Reset(DecisionKind.Shop, null, actingSeat: seat, context: context);
        List<MerchantEntry> entries = new List<MerchantEntry>(inventory.AllEntries);
        for (int i = 0; i < entries.Count; i++)
        {
            MerchantEntry e = entries[i];
            if (e.IsStocked && e.EnoughGold)
            {
                d.Add(Verb.ChooseOption, seat, GameRef.OfShopEntry(e, i));
            }
        }
        d.Add(Verb.Proceed, seat);
    }

    /// <summary>
    /// SpireHost.Driver.Rooms/Rest.cs RestHandler.Step (single seat: no MEND). Successes = the successful choices of this
    /// visit, which RestSiteSynchronizer.ChooseOption records in the run history entry of this map point (:192).
    /// </summary>
    public static bool Rest(RunState run, Player player, int seat, RestContext context, Decision d)
    {
        IReadOnlyList<RestSiteOption> options = RunManager.Instance.RestSiteSynchronizer.GetOptionsForPlayer(player);
        int successes = run.CurrentMapPointHistoryEntry?.GetEntry(player.NetId).RestSiteChoices.Count ?? 0;
        context.Options = options;
        context.Successes = successes;
        d.Reset(DecisionKind.Rest, null, actingSeat: seat, context: context);
        for (int i = 0; i < options.Count; i++)
        {
            if (!options[i].IsEnabled || options[i] is MendRestSiteOption)
            {
                continue;
            }
            d.Add(Verb.ChooseOption, seat, GameRef.OfRestOption(options[i], i));
        }
        if (successes > 0 || options.Count == 0)
        {
            d.Add(Verb.Proceed, seat);
        }
        return d.Actions.Count > 0;
    }

    /// <summary>SpireHost.Driver.Events/EventRoomHandler.cs Step (multi-seat aware, not a FakeMerchant shop).</summary>
    public static bool Event(RunManager rm, RunState run, EventModel ev, Player owner, int seat, EventContext context, Decision d)
    {
        context.BeginPage(ev);
        context.SeatVotes.Clear();
        if (run.Players.Count > 1 && ev.IsShared)
        {
            for (int s = 0; s < run.Players.Count; s++)
            {
                uint? v = rm.EventSynchronizer.GetPlayerVote(run.Players[s]);
                context.SeatVotes.Add(v.HasValue ? (int)v.Value : -1);
            }
        }
        d.Reset(DecisionKind.Event, null, actingSeat: seat, context: context);
        if (ev.IsFinished)
        {
            context.AddSynthesizedProceed();
            d.Add(Verb.Proceed, seat);
            return true;
        }
        IReadOnlyList<EventOption> options = ev.CurrentOptions;
        for (int i = 0; i < options.Count; i++)
        {
            EventOption o = options[i];
            bool willKill = o.WillKillPlayer?.Invoke(owner) ?? false;
            EventOptionInfo view = context.AddOption(o, i, willKill);
            if (o.IsLocked)
            {
                continue;
            }
            if (o.WasChosen && o.DisableOnChosen)
            {
                continue;
            }
            view.Legal = true;
            d.Add(Verb.ChooseOption, seat, GameRef.OfEventOption(o, i));
        }
        return d.Actions.Count > 0;
    }

    /// <summary>SpireHost.Driver.Events/Frames.cs CrystalFrame.Build.</summary>
    public static void Crystal(CrystalSphereMinigame m, int seat, CrystalContext context, Decision d)
    {
        context.Minigame = m;
        context.FillPublicView();
        d.Reset(DecisionKind.Crystal, null, actingSeat: seat, context: context);
        CrystalSphereCell[,] cells = m.cells;
        int w = cells.GetLength(0);
        int h = cells.GetLength(1);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                CrystalSphereCell c = cells[x, y];
                if (!c.IsHidden)
                {
                    continue;
                }
                GameRef cell = GameRef.OfCrystalCell(c, y * w + x);
                d.Add(Verb.CrystalClick, seat, cell, aux: (int)CrystalSphereMinigame.CrystalSphereToolType.Small);
                d.Add(Verb.CrystalClick, seat, cell, aux: (int)CrystalSphereMinigame.CrystalSphereToolType.Big);
            }
        }
    }

    /// <summary>SpireHost.Driver.Events/Frames.cs BundleFrame.Build.</summary>
    public static void Bundle(Player player, int seat, IReadOnlyList<IReadOnlyList<CardModel>> bundles, bool canSkip, BundleContext context, Decision d)
    {
        context.Player = player;
        context.Bundles = bundles;
        context.CanSkip = canSkip;
        d.Reset(DecisionKind.Bundle, null, actingSeat: seat, context: context);
        for (int i = 0; i < bundles.Count; i++)
        {
            d.Add(Verb.ChooseOption, seat, GameRef.OfBundle(bundles[i], i));
        }
        if (canSkip)
        {
            d.Add(Verb.Skip, seat);
        }
    }

    /// <summary>SpireHost.Driver.Rooms/Treasure.cs TreasureHandler.Step (multi-seat aware).</summary>
    public static void Treasure(RunState run, TreasureRoom room, TreasurePhase page, IReadOnlyList<RelicModel> relics, bool finished, int seat, TreasureContext context, Decision d)
    {
        context.Room = room;
        context.Finished = finished;
        context.SeatVotes.Clear();
        context.Relics = page == TreasurePhase.Relic && !finished ? relics : Array.Empty<RelicModel>();
        d.Reset(DecisionKind.Treasure, null, actingSeat: seat, subKind: (int)page, context: context);
        if (page == TreasurePhase.Chest)
        {
            d.Add(Verb.OpenChest, seat);
            return;
        }
        if (finished)
        {
            d.Add(Verb.Proceed, seat);
            return;
        }
        for (int i = 0; i < relics.Count; i++)
        {
            d.Add(Verb.ChooseOption, seat, GameRef.OfTreasureRelic(relics[i], i));
        }
        if (run.Players.Count == 1)
        {
            d.Add(Verb.Skip, seat);
        }
    }

    /// <summary>
    /// SpireHost.Driver.Rooms/Potions.cs OutOfCombatPotions.Extend: out-of-combat use / discard on MAP / SHOP / REST /
    /// EVENT / REWARD / TREASURE frames (never on nested selection frames).
    /// </summary>
    public static void ExtendPotions(RunState run, Player player, int seat, Decision d)
    {
#if STS2_V0111
        if (CombatManager.Instance.IsInProgress || run.IsGameOver)
#else
        if (CombatManager.Instance.IsInProgress || run.IsGameOver || RunManager.Instance.IsPotionUseLocked)
#endif
        {
            return;
        }
        if (player.Creature.IsDead || !player.CanUseOrRemovePotions)
        {
            return;
        }
        IReadOnlyList<PotionModel?> slots = player.PotionSlots;
        for (int i = 0; i < slots.Count; i++)
        {
            PotionModel? p = slots[i];
            if (p == null || p.IsQueued || p.HasBeenRemovedFromState)
            {
                continue;
            }
            d.Add(Verb.DiscardPotion, seat, GameRef.OfPotionSlot(player, i), payload: p);
            if (TryUiUse(p, player, run, d.Kind, out Creature? target))
            {
                d.Add(Verb.UsePotion, seat, GameRef.OfPotionSlot(player, i), payload: target);
            }
        }
    }

    public static bool TryUiUse(PotionModel p, Player owner, RunState run, DecisionKind kind, out Creature? target)
    {
        target = null;
        // Vanilla FoulPotion.PassesCustomUsabilityCheck flips false whenever NMerchantInventory.IsOpen == true
        // (e.g., after buying any item in a shop) and wrongly returns true on MAP over a MerchantRoom.
        // Match SpireHost (RoomsPatches.cs / EventPatches.cs): legal throughout Shop frames in MerchantRoom
        // or pre-fight FakeMerchant; Assist.cs automatically closes the shop rug before throwing.
        bool customOk = p is FoulPotion
            ? kind == DecisionKind.Shop && (
                  run.CurrentRoom is MerchantRoom
                  || (run.CurrentRoom is EventRoom er && er.LocalMutableEvent is FakeMerchant fm && !fm.StartedFight))
            : p.PassesCustomUsabilityCheck;
        if (p.Usage != PotionUsage.AnyTime || !customOk)
        {
            return false;
        }
        TargetType tt = p.TargetType;
        Creature self = owner.Creature;
        if (tt == TargetType.AnyEnemy || p.CanThrowAtAlly())
        {
            return false;
        }
        Creature? uiTarget = tt == TargetType.Self ? self : null;
        Creature? enqueued = uiTarget ?? (p.IsValidTarget(self) ? self : null);
        Creature? atExecution = enqueued != null ? enqueued.Player!.Creature : (tt != TargetType.TargetedNoCreature ? self : null);
        if (!p.IsValidTarget(atExecution))
        {
            return false;
        }
        target = uiTarget;
        return true;
    }
}
