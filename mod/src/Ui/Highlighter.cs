using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Rewards;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireHost.Driver;

namespace SpireAdvisor.Ui;

/// <summary>A game UI node that belongs to an action, and what part of the action it is.</summary>
public struct UiTarget
{
    public Control Node;

    /// <summary>0 = what you click (card, button, map node), 1 = the target of a card / potion.</summary>
    public int Role;
}

/// <summary>
/// Finds the game's own UI nodes for a legal action (read only: nodes are looked up, never changed). The same lookups the
/// assist uses to click; here they only tell the highlighter where to draw.
/// </summary>
public static class UiLocator
{
    public static void Find(DecisionKind kind, LegalAction a, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? selection, List<UiTarget> into)
    {
        into.Clear();
        IOverlayScreen? top = NOverlayStack.Instance?.Peek();
        Node? topNode = top as Node;
        bool topValid = topNode != null && GodotObject.IsInstanceValid(topNode);
        switch (a.Verb)
        {
            case Verb.PlayCard:
                Add(into, HandHolder(a.Source.Card), 0);
                Add(into, CreatureNode(a.Target), 1);
                return;
            case Verb.UsePotion:
            case Verb.DiscardPotion:
            {
                NRun? nrun = NRun.Instance;
                IReadOnlyList<MegaCrit.Sts2.Core.Nodes.Potions.NPotionHolder>? holders =
#if STS2_V0111
                    nrun != null && GodotObject.IsInstanceValid(nrun) && nrun.GlobalUi?.TopBar?.PotionContainer?._potionHolders != null
                        ? Assist.FindAll<MegaCrit.Sts2.Core.Nodes.Potions.NPotionHolder>(nrun.GlobalUi.TopBar.PotionContainer._potionHolders)
                        : null;
#else
                    nrun != null && GodotObject.IsInstanceValid(nrun) ? nrun.GlobalUi?.TopBar?.PotionContainer?.Holders : null;
#endif
                if (holders != null && a.Source.Index >= 0 && a.Source.Index < holders.Count)
                {
                    Add(into, holders[a.Source.Index], 0);
                }
                Add(into, CreatureNode(a.Target), 1);
                return;
            }
            case Verb.EndTurn:
            {
                NCombatRoom? combatRoom = NCombatRoom.Instance;
                Add(into, combatRoom != null && GodotObject.IsInstanceValid(combatRoom) ? combatRoom.Ui?.EndTurnButton : null, 0);
                return;
            }
            case Verb.Travel:
            {
                NMapScreen? map = NMapScreen.Instance;
                MapPoint mp = a.Source.MapPoint;
                Add(into, map != null && GodotObject.IsInstanceValid(map) ? Assist.FindAll<NMapPoint>(map).FirstOrDefault(p => GodotObject.IsInstanceValid(p) && p.Point == mp) : null, 0);
                return;
            }
        }
        switch (kind)
        {
            case DecisionKind.Confirm:
            {
                if (NModalContainer.Instance?.OpenModal is NAbandonRunConfirmPopup popup
                    && GodotObject.IsInstanceValid(popup)
                    && popup._verticalPopup is NVerticalPopup vp
                    && GodotObject.IsInstanceValid(vp))
                {
                    Add(into, a.Source.Index == 1 ? vp.YesButton : vp.NoButton, 0);
                }
                return;
            }
            case DecisionKind.Reward when topValid && top is NRewardsScreen rs:
                Add(into, a.Verb == Verb.Proceed ? rs._proceedButton : Assist.FindAll<NRewardButton>(rs).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && b.Reward == a.Source.Reward), 0);
                return;
            case DecisionKind.CardReward when topValid && top is NCardRewardSelectionScreen cr:
                if (a.Verb == Verb.PickOfferCard)
                {
                    Add(into, cr._cardRow != null && GodotObject.IsInstanceValid(cr._cardRow)
                        ? Assist.FindAll<NCardHolder>(cr._cardRow).FirstOrDefault(h => GodotObject.IsInstanceValid(h) && !h.IsQueuedForDeletion() && h.CardModel == a.Source.Card)?.Hitbox
                        : null, 0);
                }
                else
                {
                    int k = IndexOf(cr._extraOptions, a.Source.Object);
                    if (cr._rewardAlternativesContainer != null && GodotObject.IsInstanceValid(cr._rewardAlternativesContainer))
                    {
                        List<NCardRewardAlternativeButton> alts = Assist.FindAll<NCardRewardAlternativeButton>(cr._rewardAlternativesContainer).Where(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion()).ToList();
                        Add(into, k >= 0 && k < alts.Count ? alts[k] : null, 0);
                    }
                }
                return;
            case DecisionKind.CardSelect:
                CardSelect(a, selKind, picked, selection, topValid ? top : null, into);
                return;
            case DecisionKind.Event:
                Event(a, topValid ? top : null, into);
                return;
            case DecisionKind.Rest:
            {
                NRestSiteRoom? rest = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.RestSiteRoom : null;
                if (rest != null && GodotObject.IsInstanceValid(rest))
                {
                    Add(into, a.Verb == Verb.Proceed
                        ? rest.ProceedButton
                        : Assist.FindAll<NRestSiteButton>(rest).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && !b.IsQueuedForDeletion() && ReferenceEquals(b.Option, a.Source.RestOption)), 0);
                }
                return;
            }
            case DecisionKind.Shop:
                Shop(a, into);
                return;
            case DecisionKind.Treasure:
            {
                NTreasureRoom? t = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.TreasureRoom : null;
                if (t == null || !GodotObject.IsInstanceValid(t))
                {
                    return;
                }
                if (a.Verb == Verb.OpenChest)
                {
                    Add(into, t._chestButton, 0);
                }
                else if (a.Verb == Verb.ChooseOption)
                {
#if STS2_V0111
                    var col = t._relicCollection != null && GodotObject.IsInstanceValid(t._relicCollection) ? t._relicCollection : null;
                    IReadOnlyList<MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic.NTreasureRoomRelicHolder>? holders = col == null ? null
                        : (MegaCrit.Sts2.Core.Runs.RunManager.Instance.DebugOnlyGetState()?.Players.Count > 1
                            ? (IReadOnlyList<MegaCrit.Sts2.Core.Nodes.Screens.TreasureRoomRelic.NTreasureRoomRelicHolder>)col._multiplayerHolders
                            : new[] { col.SingleplayerRelicHolder });
#else
                    var holders = t._relicCollection != null && GodotObject.IsInstanceValid(t._relicCollection) ? t._relicCollection.HoldersInUse : null;
#endif
                    Add(into, holders != null && a.Source.Index >= 0 && a.Source.Index < holders.Count ? holders[a.Source.Index] : null, 0);
                }
                else
                {
                    Add(into, t.ProceedButton, 0);
                }
                return;
            }
            case DecisionKind.Bundle when topValid && top is NChooseABundleSelectionScreen bs:
                if (bs._bundlePreviewContainer != null && GodotObject.IsInstanceValid(bs._bundlePreviewContainer) && bs._bundlePreviewContainer.Visible)
                {
                    bool same = a.Verb == Verb.ChooseOption && bs._selectedBundle != null && ReferenceEquals(bs._selectedBundle.Bundle, a.Source.Object);
                    Add(into, same ? bs._previewConfirmButton : bs._previewCancelButton, 0);
                }
                else
                {
                    Add(into, a.Verb == Verb.Skip
#if STS2_V0111
                        ? null
#else
                        ? bs._skipButton
#endif
                        : Assist.FindAll<NCardBundle>(bs).FirstOrDefault(b => GodotObject.IsInstanceValid(b) && ReferenceEquals(b.Bundle, a.Source.Object))?.Hitbox, 0);
                }
                return;
            case DecisionKind.Crystal when topValid && top is NCrystalSphereScreen cs:
            {
                CrystalSphereCell cell = (CrystalSphereCell)a.Source.Object!;
                Add(into, Assist.FindAll<NCrystalSphereCell>(cs).FirstOrDefault(c => GodotObject.IsInstanceValid(c) && ReferenceEquals(c.Entity, cell)), 0);
                CrystalSphereMinigame.CrystalSphereToolType tool = (CrystalSphereMinigame.CrystalSphereToolType)a.Aux;
                if (cs._entity.CrystalSphereTool != tool)
                {
                    Add(into, tool == CrystalSphereMinigame.CrystalSphereToolType.Big ? cs._bigDivinationButton : cs._smallDivinationButton, 0);
                }
                return;
            }
        }
    }

    private static void CardSelect(LegalAction a, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? b, IOverlayScreen? top, List<UiTarget> into)
    {
        bool handMode = selKind is CardSelectKind.Hand or CardSelectKind.HandDiscard or CardSelectKind.HandUpgrade;
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand != null && !GodotObject.IsInstanceValid(hand))
        {
            hand = null;
        }
        switch (a.Verb)
        {
            case Verb.SelectCard:
            {
                HashSet<CardModel> instances = new HashSet<CardModel>();
                if (b != null)
                {
                    foreach (CardModel c in b.Raw)
                    {
                        if (b.OrdinalOf(c) == a.Source.Index && !picked.Contains(c))
                        {
                            instances.Add(c);
                        }
                    }
                }
                else
                {
                    instances.Add(a.Source.Card);
                }
                if (handMode)
                {
                    Add(into, hand?.ActiveHolders.FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardNode?.Model is CardModel cm && instances.Contains(cm))?.Hitbox, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindAll<NCardHolder>(screen).FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardModel != null && instances.Contains(h.CardModel) && h.IsVisibleInTree())?.Hitbox, 0);
                }
                return;
            }
            case Verb.ConfirmSelection:
                if (handMode)
                {
                    Add(into, hand?._selectModeConfirmButton, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindDeckConfirmButton(screen, preferPreview: true), 0);
                }
                return;
            case Verb.Skip:
                if (top is NChooseACardSelectionScreen choose && GodotObject.IsInstanceValid(choose))
                {
                    Add(into, choose._skipButton, 0);
                }
                else if (handMode)
                {
                    Add(into, hand?._selectModeConfirmButton, 0);
                }
                else if (top is Node screen && GodotObject.IsInstanceValid(screen))
                {
                    Add(into, Assist.FindDeckConfirmButton(screen, preferPreview: true), 0);
                }
                return;
            case Verb.Cancel:
                if (top is Node s && GodotObject.IsInstanceValid(s))
                {
                    Assist.FindDeckCancelButtons(s, out NBackButton? previewCancel, out NBackButton? closeBtn);
                    Control? target = Assist.Clickable(previewCancel)
                        ? previewCancel
                        : Assist.Clickable(closeBtn)
                            ? closeBtn
                            : Assist.FindAll<NBackButton>(s).FirstOrDefault(Assist.Clickable);
                    Add(into, target, 0);
                }
                return;
        }
    }

    private static void Event(LegalAction a, IOverlayScreen? top, List<UiTarget> into)
    {
        if (a.Verb == Verb.Proceed && top is NCrystalSphereScreen crystal && GodotObject.IsInstanceValid(crystal))
        {
            Add(into, crystal._proceedButton, 0);
            return;
        }
        NEventRoom? ev = NRun.Instance != null && GodotObject.IsInstanceValid(NRun.Instance) ? NRun.Instance.EventRoom : null;
        if (ev == null || !GodotObject.IsInstanceValid(ev) || ev.Layout == null || !GodotObject.IsInstanceValid(ev.Layout))
        {
            return;
        }
        if (ev.Layout is NAncientEventLayout anc && GodotObject.IsInstanceValid(anc)
            && anc._dialogueHitbox is Control hit && GodotObject.IsInstanceValid(hit)
            && hit.Visible && (hit is not MegaCrit.Sts2.Core.Nodes.GodotExtensions.NClickableControl cc || cc.IsEnabled))
        {
            Add(into, hit, 0);
            return;
        }
        List<NEventOptionButton> buttons = ev.Layout.OptionButtons.Where(b => GodotObject.IsInstanceValid(b) && b.Option != null && !b.IsQueuedForDeletion()).ToList();
        Add(into, a.Verb == Verb.Proceed ? buttons.FirstOrDefault(b => b.IsVisibleInTree()) : buttons.FirstOrDefault(b => ReferenceEquals(b.Option, a.Source.EventOption)), 0);
    }

    private static void Shop(LegalAction a, List<UiTarget> into)
    {
        NRun? nrun = NRun.Instance;
        if (nrun == null || !GodotObject.IsInstanceValid(nrun))
        {
            return;
        }
        NMerchantRoom? room = nrun.MerchantRoom;
        if (room != null && !GodotObject.IsInstanceValid(room))
        {
            room = null;
        }
        NFakeMerchant? fake = nrun.EventRoom != null && GodotObject.IsInstanceValid(nrun.EventRoom) ? nrun.EventRoom.CustomEventNode as NFakeMerchant : null;
        if (fake != null && !GodotObject.IsInstanceValid(fake))
        {
            fake = null;
        }
        NMerchantInventory? inv = room != null ? room.Inventory : fake?.Inventory;
        if (inv != null && !GodotObject.IsInstanceValid(inv))
        {
            inv = null;
        }
        if (a.Verb == Verb.Proceed)
        {
            // leaving with the inventory open starts with its close button; the proceed button is marked once it is closed
            Add(into, inv != null && inv.IsOpen ? inv._backButton : room != null ? room.ProceedButton : fake?._proceedButton, 0);
            return;
        }
        if (inv != null && inv.IsOpen)
        {
            // the slot's click area: the slot root's own rect does not match the card / relic / potion drawn in it
            Add(into, Assist.FindAll<NMerchantSlot>(inv).FirstOrDefault(s => GodotObject.IsInstanceValid(s) && ReferenceEquals(s.Entry, a.Source.Object))?.Hitbox, 0);
            return;
        }
        // the inventory is closed: the merchant opens it
        Add(into, room != null ? room.MerchantButton : fake?.MerchantButton, 0);
    }

    private static Control? HandHolder(CardModel card)
    {
        NPlayerHand? hand = NPlayerHand.Instance;
        if (hand == null || !GodotObject.IsInstanceValid(hand))
        {
            return null;
        }
        return hand.ActiveHolders.FirstOrDefault(h => GodotObject.IsInstanceValid(h) && h.CardNode != null && h.CardNode.Model == card)?.Hitbox;
    }

    private static Control? CreatureNode(GameRef target)
    {
        if (target.IsNone)
        {
            return null;
        }
        NCombatRoom? combat = NCombatRoom.Instance;
        if (combat == null || !GodotObject.IsInstanceValid(combat))
        {
            return null;
        }
        return combat.GetCreatureNode(target.Creature)?.Hitbox;
    }

    private static int IndexOf<T>(IReadOnlyList<T> list, object? o)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], o))
            {
                return i;
            }
        }
        return -1;
    }

    private static void Add(List<UiTarget> into, Control? node, int role)
    {
        if (node != null && GodotObject.IsInstanceValid(node))
        {
            into.Add(new UiTarget { Node = node, Role = role });
        }
    }
}

/// <summary>
/// Frames on the game's own UI: the recommended action pulses in gold with a badge "推荐 62%", the next ones get a small
/// badge with their probability; a card's target is framed too. Drawn on a CanvasLayer of the mod (just under the HUD),
/// mouse-transparent, positions read from the game nodes every frame (map scrolling, hand animations).
/// </summary>
public sealed class Highlighter
{
    private sealed class Mark
    {
        public Panel Frame = null!;
        public StyleBoxFlat Style = null!;
        public Label Badge = null!;
        public Control? Node;
        public int Rank;
        public int Role;
        public bool BadgeOnly;
    }

    private readonly CanvasLayer _layer;
    private readonly Control _fxCanvas;
    private readonly List<Mark> _marks = new List<Mark>();
    private readonly List<UiTarget> _tmp = new List<UiTarget>(4);
    private readonly float _scale;
    private int _used;
    private double _t;

    // Live Matrix Bezier targeting arc state (rank-0 card/potion -> target creature)
    private bool _hasArc;
    private bool _hadArc;
    private Rect2 _arcSrcRect;
    private Rect2 _arcDstRect;
    private double _topProb = 1.0;
    private bool _holdMode;

    // Floating over-the-head callouts ("?? BLUNDER", "!! BRILLIANT")
    private sealed class FloatingCallout
    {
        public Creature? Creature;
        public Label Label = null!;
        public double Age;
        public double Duration = 3.0;
    }
    private readonly List<FloatingCallout> _callouts = new List<FloatingCallout>(6);

    public bool Enabled = true;

    public Highlighter(Node parent, float scale)
    {
        _scale = scale;
        _layer = new CanvasLayer { Layer = 89, Name = "SpireAdvisorHighlights" };
        parent.AddChild(_layer);
        _fxCanvas = new Control
        {
            Name = "SpireAdvisorTargetingFx",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _fxCanvas.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _fxCanvas.Draw += DrawTargetingFx;
        _layer.AddChild(_fxCanvas);
    }

    public void SetHoldMode(bool hold) => _holdMode = hold;

    /// <summary>Spawns a floating comic callout (e.g. "?? BLUNDER") right above a player/creature sprite.</summary>
    public void FlashCallout(Creature creature, string text, bool isBlunder)
    {
        if (creature == null) return;
        Label lbl = new Label
        {
            Text = text,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = true,
        };
        Color bg = isBlunder ? new Color(0.86f, 0.11f, 0.24f, 0.96f) : new Color(0.06f, 0.78f, 0.62f, 0.96f);
        Color border = isBlunder ? new Color(1.0f, 0.62f, 0.68f, 1.0f) : new Color(0.75f, 1.0f, 0.95f, 1.0f);
        StyleBoxFlat sb = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ShadowColor = new Color(bg.R, bg.G, bg.B, 0.55f),
            ShadowSize = (int)(14 * _scale),
        };
        sb.SetBorderWidthAll(Math.Max(2, (int)(2 * _scale)));
        sb.SetCornerRadiusAll((int)(8 * _scale));
        sb.ContentMarginLeft = sb.ContentMarginRight = 10 * _scale;
        sb.ContentMarginTop = sb.ContentMarginBottom = 4 * _scale;
        lbl.AddThemeStyleboxOverride("normal", sb);
        lbl.AddThemeFontSizeOverride("font_size", (int)(17 * _scale));
        lbl.AddThemeColorOverride("font_color", isBlunder ? new Color(1f, 0.97f, 0.97f) : new Color(0.02f, 0.08f, 0.10f));
        Font? font = Hud.BoldFont ?? Hud.BodyFont;
        if (font != null) lbl.AddThemeFontOverride("font", font);
        _layer.AddChild(lbl);
        _layer.MoveChild(lbl, -1);
        _callouts.Add(new FloatingCallout { Creature = creature, Label = lbl, Age = 0, Duration = 3.0 });
    }

    public void Dispose()
    {
        Clear();
        if (GodotObject.IsInstanceValid(_layer))
        {
            _layer.GetParent()?.RemoveChild(_layer);
            _layer.QueueFree();
        }
    }

    /// <summary>For the coverage check of the test driver: the recommended action resolved to a game node, and a mark of it is on screen.</summary>
    public (bool resolved, bool visible, string nodes) TopStatus()
    {
        bool resolved = false, visible = false;
        List<string> names = new List<string>();
        for (int i = 0; i < _used; i++)
        {
            Mark m = _marks[i];
            if (m.Rank != 0 || m.Role != 0)
            {
                continue;
            }
            resolved = true;
            visible |= m.Frame.Visible || m.Badge.Visible;
            names.Add(m.Node == null ? "null" : m.Node.GetType().Name + (GodotObject.IsInstanceValid(m.Node) ? " " + ScreenRect(m.Node).Size : " (freed)"));
        }
        return (resolved, visible, string.Join(", ", names));
    }

    public void Clear()
    {
        for (int i = 0; i < _used; i++)
        {
            _marks[i].Node = null;
            _marks[i].Frame.Visible = false;
            _marks[i].Badge.Visible = false;
        }
        _used = 0;
        _hasArc = false;
        _fxCanvas.QueueRedraw();
    }

    /// <summary>Marks the actions of <paramref name="ranked"/> (row index, probability, already merged by label) on the game UI.</summary>
    public void Set(DecisionKind kind, IReadOnlyList<LegalAction> actions, CardSelectKind selKind, IReadOnlyCollection<CardModel> picked, CardSelectBuilder? selection,
        IReadOnlyList<(int row, double prob)> ranked, bool auto)
    {
        Clear();
        if (!Enabled)
        {
            return;
        }
        bool zh = Labels.Chinese;
        _topProb = ranked.Count > 0 ? ranked[0].prob : 1.0;
        HashSet<Control> taken = new HashSet<Control>();
        for (int rank = 0; rank < ranked.Count; rank++)
        {
            LegalAction act = actions[ranked[rank].row];
            UiLocator.Find(kind, act, selKind, picked, selection, _tmp);
            foreach (UiTarget t in _tmp)
            {
                if (rank > 0 && t.Role == 1)
                {
                    continue; // only the recommended card's target is framed
                }
                if (!taken.Add(t.Node))
                {
                    continue; // a better-ranked action already marks this node (e.g. the merchant for every purchase)
                }
                Mark m = Next();
                // overlapping hand cards: only the recommended one gets a frame, the others just their badge
                m.BadgeOnly = rank > 0 && act.Verb == Verb.PlayCard && t.Role == 0;
                m.Node = t.Node;
                m.Rank = rank;
                m.Role = t.Role;
                string pct = (ranked[rank].prob * 100).ToString(ranked[rank].prob >= 0.995 ? "0" : "0.0") + "%";
                m.Badge.Text = t.Role == 1
                    ? (zh ? "目标" : "target")
                    : rank == 0 ? (auto ? (zh ? "自动 " : "auto ") : (zh ? "推荐 " : "best ")) + pct : (rank + 1) + "  " + pct;
                Color topCol = _holdMode ? Hud.Magenta : (_topProb >= 0.65 ? Hud.Gold : Hud.Mid);
                Color c = rank == 0 ? topCol : Hud.Cyan;
                m.Style.BorderColor = t.Role == 1 ? topCol : c;
                m.Style.BgColor = rank == 0 && t.Role == 0 ? new Color(topCol, 0.12f) : new Color(0, 0, 0, 0);
                m.Style.ShadowColor = new Color(topCol, 0.45f);
                m.Style.ShadowSize = rank == 0 ? (int)(14 * _scale) : 0;
                m.Style.SetBorderWidthAll(Math.Max(1, (int)((rank == 0 ? 3 : 2) * _scale)));
                m.Badge.AddThemeColorOverride("font_color", rank == 0 && t.Role == 0 ? new Color(0.02f, 0.06f, 0.08f) : Hud.Cream);
                StyleBoxFlat badgeBox = (StyleBoxFlat)m.Badge.GetThemeStylebox("normal");
                badgeBox.BgColor = t.Role == 1 ? new Color(0.06f, 0.16f, 0.22f, 0.94f) : rank == 0 ? new Color(topCol, 0.96f) : new Color(0.04f, 0.08f, 0.14f, 0.90f);
                m.Badge.ResetSize();
            }
        }
        // Draw targeting FX above frames and badges of rank > 0, with rank-0 badges crisply on top
        _layer.MoveChild(_fxCanvas, -1);
        for (int i = 0; i < _used; i++)
        {
            if (_marks[i].Rank == 0)
            {
                _layer.MoveChild(_marks[i].Frame, -1);
                _layer.MoveChild(_marks[i].Badge, -1);
            }
        }
        Update(0);
    }

    private Mark Next()
    {
        if (_used == _marks.Count)
        {
            Mark m = new Mark();
            m.Style = new StyleBoxFlat { BgColor = new Color(0, 0, 0, 0), ShadowColor = new Color(Hud.Gold, 0.35f), ShadowSize = (int)(8 * _scale) };
            m.Style.SetCornerRadiusAll((int)(10 * _scale));
            m.Frame = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
            m.Frame.AddThemeStyleboxOverride("panel", m.Style);
            _layer.AddChild(m.Frame);
            m.Badge = new Label { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
            StyleBoxFlat bb = new StyleBoxFlat();
            bb.SetCornerRadiusAll((int)(6 * _scale));
            bb.ContentMarginLeft = bb.ContentMarginRight = 6 * _scale;
            bb.ContentMarginTop = bb.ContentMarginBottom = 1 * _scale;
            m.Badge.AddThemeStyleboxOverride("normal", bb);
            m.Badge.AddThemeFontSizeOverride("font_size", (int)(15 * _scale));
            Font? font = Hud.BoldFont ?? Hud.BodyFont;
            if (font != null)
            {
                m.Badge.AddThemeFontOverride("font", font);
            }
            _layer.AddChild(m.Badge);
            _marks.Add(m);
        }
        return _marks[_used++];
    }

    /// <summary>Every frame: follow the nodes (they move), pulse the recommended one, hide what is not on screen.</summary>
    public void Update(double delta)
    {
        _t += delta;
        float pulse = 0.65f + 0.35f * (float)Math.Sin(_t * 5.0);
        bool foundSrc = false, foundDst = false;
        Rect2 srcR = default, dstR = default;
        for (int i = 0; i < _used; i++)
        {
            Mark m = _marks[i];
            Control? n = m.Node;
            if (n == null || !GodotObject.IsInstanceValid(n) || !n.IsVisibleInTree())
            {
                m.Frame.Visible = false;
                m.Badge.Visible = false;
                continue;
            }
            Rect2 r = ScreenRect(n);
            if (r.Size.X < 4 || r.Size.Y < 4)
            {
                m.Frame.Visible = false;
                m.Badge.Visible = false;
                continue;
            }
            // wide rows (event options, rewards, rest buttons) are stacked: the frame stays inside the row, the badge sits
            // inside its right end; compact things (cards, map nodes, enemies) get a margin and the badge above them
            bool wide = r.Size.X > 2.5f * r.Size.Y;
            float pad = wide ? 0 : 6 * _scale;
            m.Frame.Position = r.Position - new Vector2(pad, pad);
            m.Frame.Size = r.Size + new Vector2(2 * pad, 2 * pad);
            m.Frame.Modulate = new Color(1, 1, 1, m.Rank == 0 ? pulse : 0.8f);
            m.Frame.Visible = !m.BadgeOnly;
            Vector2 bs = m.Badge.Size;
            Vector2 vp = n.GetViewportRect().Size;
            Vector2 pos;
            if (wide)
            {
                pos = new Vector2(r.End.X - bs.X - 12 * _scale, r.Position.Y + (r.Size.Y - bs.Y) * 0.5f);
            }
            else
            {
                pos = new Vector2(r.Position.X + r.Size.X * 0.5f - bs.X * 0.5f, r.Position.Y - pad - bs.Y - 2 * _scale);
                if (pos.Y < 0)
                {
                    pos.Y = r.End.Y + pad + 2 * _scale;
                }
            }
            if (vp.X > 0)
            {
                pos.X = Math.Clamp(pos.X, 0, Math.Max(0, vp.X - bs.X));
            }
            if (vp.Y > 0)
            {
                pos.Y = Math.Clamp(pos.Y, 0, Math.Max(0, vp.Y - bs.Y));
            }
            m.Badge.Position = pos;
            m.Badge.Visible = true;
            if (m.Rank == 0 && m.Role == 0) { foundSrc = true; srcR = r; }
            else if (m.Rank == 0 && m.Role == 1) { foundDst = true; dstR = r; }
        }
        _hasArc = Enabled && foundSrc && foundDst;
        if (_hasArc)
        {
            _arcSrcRect = srcR;
            _arcDstRect = dstR;
            _fxCanvas.Visible = true;
            _fxCanvas.QueueRedraw();
            _hadArc = true;
        }
        else if (_hadArc)
        {
            _hadArc = false;
            _fxCanvas.Visible = false;
            _fxCanvas.QueueRedraw();
        }
        UpdateCallouts(delta);
    }

    private void UpdateCallouts(double delta)
    {
        if (_callouts.Count == 0) return;
        NCombatRoom? combat = NCombatRoom.Instance;
        bool combatValid = combat != null && GodotObject.IsInstanceValid(combat);
        for (int i = _callouts.Count - 1; i >= 0; i--)
        {
            FloatingCallout fc = _callouts[i];
            fc.Age += delta;
            if (fc.Age >= fc.Duration || !GodotObject.IsInstanceValid(fc.Label))
            {
                if (GodotObject.IsInstanceValid(fc.Label)) fc.Label.QueueFree();
                _callouts.RemoveAt(i);
                continue;
            }
            Control? hitbox = combatValid && fc.Creature != null ? combat!.GetCreatureNode(fc.Creature)?.Hitbox : null;
            if (hitbox == null || !GodotObject.IsInstanceValid(hitbox) || !hitbox.IsVisibleInTree())
            {
                fc.Label.Visible = false;
                continue;
            }
            Rect2 r = ScreenRect(hitbox);
            fc.Label.ResetSize();
            Vector2 bs = fc.Label.Size;
            float prog = (float)(fc.Age / fc.Duration);
            float rise = (28f + 56f * prog) * _scale;
            float wobble = prog < 0.18f ? (float)Math.Sin(fc.Age * 45.0) * 5f * _scale : 0f;
            float alpha = prog > 0.72f ? Math.Clamp(1f - (prog - 0.72f) / 0.28f, 0f, 1f) : 1f;
            Vector2 vp = hitbox.GetViewportRect().Size;
            float x = r.Position.X + r.Size.X * 0.5f - bs.X * 0.5f + wobble;
            float y = r.Position.Y - bs.Y - rise;
            if (vp.X > 0) x = Math.Clamp(x, 8f, Math.Max(8f, vp.X - bs.X - 8f));
            if (vp.Y > 0) y = Math.Clamp(y, 8f, Math.Max(8f, vp.Y - bs.Y - 8f));
            fc.Label.Position = new Vector2(x, y);
            fc.Label.Modulate = new Color(1f, 1f, 1f, alpha);
            fc.Label.Visible = true;
        }
    }

    private void DrawTargetingFx()
    {
        if (!_hasArc) return;
        Color col = _holdMode ? Hud.Magenta : (_topProb >= 0.65 ? Hud.Gold : Hud.Mid);
        Vector2 p0 = new Vector2(_arcSrcRect.Position.X + _arcSrcRect.Size.X * 0.5f, _arcSrcRect.Position.Y + 6f * _scale);
        Vector2 p2 = new Vector2(_arcDstRect.Position.X + _arcDstRect.Size.X * 0.5f, _arcDstRect.Position.Y + _arcDstRect.Size.Y * 0.45f);
        Vector2 mid = (p0 + p2) * 0.5f;
        float dist = p0.DistanceTo(p2);
        float arch = Math.Clamp(dist * 0.28f, 60f * _scale, 240f * _scale);
        Vector2 p1 = new Vector2(mid.X, Math.Min(p0.Y, p2.Y) - arch);

        const int segs = 28;
        Vector2[] pts = new Vector2[segs + 1];
        for (int i = 0; i <= segs; i++)
        {
            float u = (float)i / segs;
            float inv = 1f - u;
            pts[i] = inv * inv * p0 + 2f * inv * u * p1 + u * u * p2;
        }

        // Layered neon glow arc (outer aura + mid neon + hot core)
        float glowPulse = 0.85f + 0.15f * (float)Math.Sin(_t * 6.0);
        _fxCanvas.DrawPolyline(pts, new Color(col, 0.16f * glowPulse), 15f * _scale, antialiased: true);
        _fxCanvas.DrawPolyline(pts, new Color(col, 0.46f * glowPulse), 6.2f * _scale, antialiased: true);
        _fxCanvas.DrawPolyline(pts, new Color(0.90f, 1.0f, 0.98f, 0.92f), 2.2f * _scale, antialiased: true);

        // Animated energy pulses streaming from card -> target along curve
        const int beads = 6;
        for (int b = 0; b < beads; b++)
        {
            float u = (float)(((b / (double)beads) + _t * 0.65) % 1.0);
            float inv = 1f - u;
            Vector2 bp = inv * inv * p0 + 2f * inv * u * p1 + u * u * p2;
            float fade = (float)Math.Sin(u * Math.PI);
            _fxCanvas.DrawCircle(bp, 8.5f * _scale, new Color(col, 0.28f * fade));
            _fxCanvas.DrawCircle(bp, 3.6f * _scale, new Color(1f, 1f, 1f, 0.95f * fade));
        }

        // Crisp arrowhead pointing along curve tangent at target
        Vector2 dir = (pts[segs] - pts[segs - 2]).Normalized();
        Vector2 perp = new Vector2(-dir.Y, dir.X);
        float ah = 15f * _scale;
        float aw = 8.5f * _scale;
        Vector2 tip = p2;
        Vector2[] arrow = new[] { tip, tip - dir * ah + perp * aw, tip - dir * ah - perp * aw };
        _fxCanvas.DrawColoredPolygon(arrow, col);

        // Pulsing holographic corner-bracket targeting reticle around target
        float pad = (8f + 3.5f * (float)Math.Sin(_t * 5.5)) * _scale;
        float x0 = _arcDstRect.Position.X - pad, y0 = _arcDstRect.Position.Y - pad;
        float x1 = _arcDstRect.End.X + pad, y1 = _arcDstRect.End.Y + pad;
        float arm = Math.Min(24f * _scale, Math.Min(_arcDstRect.Size.X, _arcDstRect.Size.Y) * 0.32f);
        float bw = 3.0f * _scale;
        Color bcol = new Color(col, 0.92f);
        // Top-left
        _fxCanvas.DrawLine(new Vector2(x0, y0), new Vector2(x0 + arm, y0), bcol, bw, true);
        _fxCanvas.DrawLine(new Vector2(x0, y0), new Vector2(x0, y0 + arm), bcol, bw, true);
        // Top-right
        _fxCanvas.DrawLine(new Vector2(x1, y0), new Vector2(x1 - arm, y0), bcol, bw, true);
        _fxCanvas.DrawLine(new Vector2(x1, y0), new Vector2(x1, y0 + arm), bcol, bw, true);
        // Bottom-left
        _fxCanvas.DrawLine(new Vector2(x0, y1), new Vector2(x0 + arm, y1), bcol, bw, true);
        _fxCanvas.DrawLine(new Vector2(x0, y1), new Vector2(x0, y1 - arm), bcol, bw, true);
        // Bottom-right
        _fxCanvas.DrawLine(new Vector2(x1, y1), new Vector2(x1 - arm, y1), bcol, bw, true);
        _fxCanvas.DrawLine(new Vector2(x1, y1), new Vector2(x1, y1 - arm), bcol, bw, true);
    }

    /// <summary>The node's bounding box in viewport coordinates (the space of the mod's CanvasLayer), rotation / scale included.</summary>
    private static Rect2 ScreenRect(Control c)
    {
        Rect2 own = OwnRect(c);
        if (own.Size.X >= 4 && own.Size.Y >= 4)
        {
            return own;
        }
        // a container without a size of its own (card holders, shop slots ...): its click area, else its visible children
        Rect2? union = null;
        ChildRects(c, 0, ref union);
        return union ?? own;
    }

    private static void ChildRects(Node n, int depth, ref Rect2? union)
    {
        if (depth > 4)
        {
            return;
        }
        foreach (Node child in n.GetChildren())
        {
            if (child is not Control cc || !cc.IsVisibleInTree())
            {
                continue;
            }
            Rect2 r = OwnRect(cc);
            if (r.Size.X >= 4 && r.Size.Y >= 4)
            {
                union = union.HasValue ? union.Value.Merge(r) : r;
                continue;
            }
            ChildRects(cc, depth + 1, ref union);
        }
    }

    private static Rect2 OwnRect(Control c)
    {
        Transform2D t = c.GetGlobalTransformWithCanvas();
        Vector2 s = c.Size;
        Vector2 a = t * Vector2.Zero, b = t * new Vector2(s.X, 0), d = t * new Vector2(0, s.Y), e = t * s;
        float minX = Math.Min(Math.Min(a.X, b.X), Math.Min(d.X, e.X)), maxX = Math.Max(Math.Max(a.X, b.X), Math.Max(d.X, e.X));
        float minY = Math.Min(Math.Min(a.Y, b.Y), Math.Min(d.Y, e.Y)), maxY = Math.Max(Math.Max(a.Y, b.Y), Math.Max(d.Y, e.Y));
        return new Rect2(minX, minY, maxX - minX, maxY - minY);
    }
}
