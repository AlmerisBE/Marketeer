using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Marketeer.Core.Logging.Contracts;
using Marketeer.Core.MarketListings.Contracts;
using Marketeer.Core.MarketPricing.Models;
using Marketeer.UI.CompetitionTracking.Contracts;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Marketeer.UI.RetainerOverlays.Services;

public class NativeRetainerListHighlighterService : IDisposable {
    private IAddonLifecycle addonLifecycle;
    private ICompetitionStateService competitionState;
    private IListingOptimizationService optimizationService;
    private IObjectTable objectTable;
    private ILoggerService logger;

    public NativeRetainerListHighlighterService(
        IAddonLifecycle addonLifecycle,
        ICompetitionStateService competitionState,
        IListingOptimizationService optimizationService,
        IObjectTable objectTable,
        ILoggerService logger) {

        this.addonLifecycle = addonLifecycle;
        this.competitionState = competitionState;
        this.optimizationService = optimizationService;
        this.objectTable = objectTable;
        this.logger = logger;

        this.addonLifecycle.RegisterListener(AddonEvent.PostUpdate, "RetainerList", this.OnRetainerListUpdate);
    }

    private unsafe void OnRetainerListUpdate(AddonEvent type, AddonArgs args) {
        try {
            var addon = (AtkUnitBase*)args.Addon.Address;
            if (addon == null || !addon->IsVisible) return;

            var localPlayer = this.objectTable.LocalPlayer;
            if (localPlayer == null) return;

            var playerName = localPlayer.Name.TextValue;
            var worldId = localPlayer.HomeWorld.RowId;

            var undercuts = this.competitionState.GetUndercutItems().Where(u => u.CharacterName == playerName && u.HomeWorldId == worldId);
            var suboptimals = this.optimizationService.GetVendorPricedListings().Where(s => s.CharacterName == playerName && s.HomeWorldId == worldId);

            var retainerActions = new Dictionary<string, (int Decreases, int Increases, int Cancels)>();

            foreach (var u in undercuts) {
                if (!retainerActions.ContainsKey(u.RetainerName)) retainerActions[u.RetainerName] = (0, 0, 0);
                var current = retainerActions[u.RetainerName];

                if (u.SuggestedAction == PricingAction.CancelListing) current.Cancels++;
                else if (u.SuggestedAction == PricingAction.IncreasePrice) current.Increases++;
                else current.Decreases++;

                retainerActions[u.RetainerName] = current;
            }

            foreach (var s in suboptimals) {
                if (!retainerActions.ContainsKey(s.RetainerName)) retainerActions[s.RetainerName] = (0, 0, 0);
                var current = retainerActions[s.RetainerName];
                current.Cancels++;
                retainerActions[s.RetainerName] = current;
            }

            this.TraverseAndHighlight(&addon->UldManager, retainerActions);
        }
        catch (Exception ex) {
            this.logger.Error(ex, "Failed to apply native highlights to RetainerList.");
        }
    }

    private unsafe void TraverseAndHighlight(AtkUldManager* uldManager, Dictionary<string, (int Decreases, int Increases, int Cancels)> actions) {
        if (uldManager == null || uldManager->NodeList == null) return;

        for (int i = 0; i < uldManager->NodeListCount; i++) {
            var node = uldManager->NodeList[i];
            if (node == null || !node->IsVisible()) continue;

            if ((ushort)node->Type >= 1000) {
                var compNode = (AtkComponentNode*)node;
                var comp = compNode->Component;
                if (comp != null) {
                    var textNodes = new List<nint>();
                    this.CollectVisibleTextNodes(&comp->UldManager, textNodes);

                    if (textNodes.Count >= 5) {
                        textNodes = textNodes.OrderBy(this.GetAbsoluteX).ToList();

                        var nameNode = (AtkTextNode*)textNodes[0];
                        var rawNameText = this.ExtractString((nint)(byte*)nameNode->NodeText.StringPtr);
                        var cleanNameText = rawNameText.Split('(')[0].Replace("=", "").Trim();

                        if (rawNameText != cleanNameText) {
                            var encodedName = Encoding.UTF8.GetBytes(cleanNameText).Concat(new byte[] { 0 }).ToArray();
                            fixed (byte* ptr = encodedName) nameNode->SetText(ptr);
                        }

                        string? matchedRetainer = null;
                        foreach (var retainerName in actions.Keys.OrderByDescending(k => k.Length)) {
                            if (cleanNameText.StartsWith(retainerName, StringComparison.InvariantCultureIgnoreCase)) {
                                matchedRetainer = retainerName;
                                break;
                            }
                        }

                        bool hasActions = false;
                        int totalActions = 0;
                        ByteColor targetColor = new ByteColor { A = 255, R = 255, G = 255, B = 255 };

                        if (matchedRetainer != null) {
                            var counts = actions[matchedRetainer];
                            totalActions = counts.Decreases + counts.Increases + counts.Cancels;

                            if (totalActions > 0) {
                                hasActions = true;
                                if (counts.Cancels > 0) targetColor = new ByteColor { A = 255, R = 255, G = 60, B = 60 };
                                else if (counts.Decreases > 0) targetColor = new ByteColor { A = 255, R = 255, G = 230, B = 90 };
                                else if (counts.Increases > 0) targetColor = new ByteColor { A = 255, R = 100, G = 200, B = 255 };
                                else targetColor = new ByteColor { A = 255, R = 255, G = 230, B = 90 };
                            }
                        }

                        foreach (var nodePtr in textNodes) {
                            ((AtkTextNode*)nodePtr)->TextColor = targetColor;
                        }

                        var marketItemsNode = (AtkTextNode*)textNodes[4];
                        var marketResNode = (AtkResNode*)marketItemsNode;

                        if (marketResNode->Width < 200) marketResNode->Width = 200;

                        var rawMarketText = this.ExtractString((nint)(byte*)marketItemsNode->NodeText.StringPtr);
                        var cleanMarketText = rawMarketText.Split('(')[0].Replace("=", "").TrimEnd(' ', '…', '.');

                        string newTextStr = hasActions ? $"{cleanMarketText} ({totalActions})" : cleanMarketText;

                        var encoded = Encoding.UTF8.GetBytes(newTextStr).Concat(new byte[] { 0 }).ToArray();
                        bool needsUpdate = true;

                        var marketStringPtr = (byte*)marketItemsNode->NodeText.StringPtr;
                        if (marketStringPtr != null && marketItemsNode->NodeText.BufUsed >= encoded.Length) {
                            var currentBytes = new ReadOnlySpan<byte>(marketStringPtr, encoded.Length);
                            if (currentBytes.SequenceEqual(encoded)) needsUpdate = false;
                        }

                        if (needsUpdate) {
                            fixed (byte* ptr = encoded) marketItemsNode->SetText(ptr);
                        }
                    }

                    this.TraverseAndHighlight(&comp->UldManager, actions);
                }
            }
        }
    }

    private unsafe void CollectVisibleTextNodes(AtkUldManager* uldManager, List<nint> list) {
        if (uldManager == null || uldManager->NodeList == null) return;

        for (int i = 0; i < uldManager->NodeListCount; i++) {
            var node = uldManager->NodeList[i];
            if (node == null || !node->IsVisible()) continue;

            if (node->Type == NodeType.Text) list.Add((nint)node);
            else if ((ushort)node->Type >= 1000) {
                var compNode = (AtkComponentNode*)node;
                if (compNode->Component != null) {
                    this.CollectVisibleTextNodes(&compNode->Component->UldManager, list);
                }
            }
        }
    }

    private unsafe float GetAbsoluteX(nint nodePtr) {
        var node = (AtkResNode*)nodePtr;
        if (node == null) return 0;

        float x = node->X;
        var parent = node->ParentNode;

        while (parent != null) {
            x += parent->X;
            parent = parent->ParentNode;
        }
        return x;
    }

    private unsafe string ExtractString(nint stringPtr) {
        if (stringPtr == IntPtr.Zero) return string.Empty;

        try {
            return MemoryHelper.ReadSeStringNullTerminated(stringPtr).TextValue ?? string.Empty;
        }
        catch (Exception) {
            return string.Empty;
        }
    }

    public void Dispose() {
        this.addonLifecycle.UnregisterListener(AddonEvent.PostUpdate, "RetainerList", this.OnRetainerListUpdate);
    }
}