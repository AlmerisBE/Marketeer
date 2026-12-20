using Dalamud.Plugin.Services;
using Marketeer.API.GameInterop.Contracts;
using Marketeer.Core.Logging.Contracts;
using Marketeer.Core.MarketListings.Contracts;
using Marketeer.Core.MarketListings.Models;
using Marketeer.Core.MarketPricing.Contracts;
using Marketeer.Core.MarketPricing.Models;
using Marketeer.Core.RetainerAutomation.Contracts;
using Marketeer.UI.Localization.Contracts;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Marketeer.Core.RetainerAutomation.Services;

public class HybridAutomationService : IHybridAutomationService, IDisposable {
    private IFramework framework;
    private IRetainerUiInteractionService uiInteraction;
    private IMarketPriceCacheService priceProvider;
    private IObjectTable objectTable;
    private ILocalizationService localization;
    private ILoggerService logger;
    private IMarketListingTrackerService listingTracker;
    private IRetainerGuidanceService guidanceService;
    private IPriceCalculationService priceCalculationService;
    private INotificationService notificationService;
    private IAutomationDelayProvider delayProvider;
    private IMarketListingProvider listingProvider;

    private TrackedListing? currentListing;
    private DateTime sequenceStartTime;
    private DateTime nextActionAt;
    private DateTime searchResultOpenTime;

    private Task<IReadOnlyList<MarketItemPricing>>? priceFetchTask;
    private int stateMachineIndex;

    public event Action<uint>? CancellationRequested;
    public bool IsActive { get; private set; }

    public HybridAutomationService(
        IFramework framework,
        IRetainerUiInteractionService uiInteraction,
        IMarketPriceCacheService priceProvider,
        IObjectTable objectTable,
        ILocalizationService localization,
        ILoggerService logger,
        IMarketListingTrackerService listingTracker,
        IRetainerGuidanceService guidanceService,
        IPriceCalculationService priceCalculationService,
        INotificationService notificationService,
        IAutomationDelayProvider delayProvider,
        IMarketListingProvider listingProvider) {

        this.framework = framework;
        this.uiInteraction = uiInteraction;
        this.priceProvider = priceProvider;
        this.objectTable = objectTable;
        this.localization = localization;
        this.logger = logger;
        this.listingTracker = listingTracker;
        this.guidanceService = guidanceService;
        this.priceCalculationService = priceCalculationService;
        this.notificationService = notificationService;
        this.delayProvider = delayProvider;
        this.listingProvider = listingProvider;

        this.priceProvider.PricesUpdated += this.OnPricesUpdated;
        this.framework.Update += this.OnFrameworkUpdate;
    }

    public void StartPriceUpdate(TrackedListing listing) {
        if (this.IsActive) return;

        this.IsActive = true;
        this.currentListing = listing;
        this.stateMachineIndex = 0;
        this.sequenceStartTime = DateTime.Now;
        this.nextActionAt = DateTime.Now.Add(this.delayProvider.GetDelay(100));
        this.searchResultOpenTime = DateTime.MinValue;
        this.priceFetchTask = null;

        this.logger.Info($"[HybridAutomation] Initiating new sale fetch for {listing.ItemName} (ID: {listing.ItemId}).");
    }

    public void StartNewSale(uint itemId, string itemName) {
        if (this.IsActive) return;

        var activeId = this.listingProvider.GetActiveRetainerId() ?? 0;

        this.IsActive = true;
        this.currentListing = new TrackedListing {
            ItemId = itemId,
            ItemName = itemName,
            PricePerUnit = 0,
            Quantity = 1,
            AssociatedRetainerId = activeId, // Attaches the listing to the currently visible retainer
            IsHq = itemId > 1000000u
        };

        this.stateMachineIndex = 1;
        this.sequenceStartTime = DateTime.Now;
        this.nextActionAt = DateTime.Now.Add(this.delayProvider.GetDelay(200));
        this.searchResultOpenTime = DateTime.MinValue;
        this.priceFetchTask = null;

        this.logger.Info($"[HybridAutomation] Initiating new sale fetch for {itemName} (ID: {itemId}).");
    }

    private void OnPricesUpdated(uint worldId, IEnumerable<uint> updatedItemIds) {
        var listing = this.currentListing;
        if (!this.IsActive || listing == null || this.priceFetchTask != null) return;

        if (updatedItemIds.Contains(listing.ItemId)) {
            var localPlayer = this.objectTable.LocalPlayer;
            if (localPlayer != null && localPlayer.CurrentWorld.RowId == worldId) {
                this.priceFetchTask = this.priceProvider.GetPricingsAsync(new[] { listing.ItemId }, worldId, false);
            }
        }
    }

    private void OnFrameworkUpdate(IFramework fw) {
        this.EvaluateTick();
    }

    public void EvaluateTick() {
        if (!this.IsActive) return;

        if ((DateTime.Now - this.sequenceStartTime).TotalSeconds > 15) {
            this.logger.Error("[HybridAutomation] Sequence timed out. Aborting.");
            this.Abort();
            return;
        }

        if (DateTime.Now < this.nextActionAt) return;

        switch (this.stateMachineIndex) {
            case 0:
                var text = this.localization.Translate("RetainerMenu_AdjustPrice");
                var index = this.uiInteraction.GetContextMenuItemIndex(text ?? "Adjust Price");
                this.uiInteraction.SelectContextMenuItem(index != -1 ? index : 0);
                this.stateMachineIndex = 1;
                this.nextActionAt = DateTime.Now.Add(this.delayProvider.GetDelay(200));
                break;

            case 1:
                if (this.uiInteraction.IsAddonReady("RetainerSell")) {
                    this.uiInteraction.OpenComparePrices();
                    this.stateMachineIndex = 2;
                    this.searchResultOpenTime = DateTime.MinValue;
                    this.nextActionAt = DateTime.Now.Add(this.delayProvider.GetDelay(1000));
                }
                break;

            case 2:
                if (this.priceFetchTask == null) {
                    if (this.uiInteraction.IsAddonReady("ItemSearchResult")) {
                        if (this.searchResultOpenTime == DateTime.MinValue) {
                            this.searchResultOpenTime = DateTime.Now;
                        }
                        else if ((DateTime.Now - this.searchResultOpenTime).TotalSeconds > 2.5) {
                            var localPlayer = this.objectTable.LocalPlayer;
                            if (localPlayer != null && this.currentListing != null) {
                                this.logger.Warning("[HybridAutomation] Live scanner timed out or market is empty. Falling back to API.");
                                this.priceFetchTask = this.priceProvider.GetPricingsAsync(new[] { this.currentListing.ItemId }, localPlayer.CurrentWorld.RowId, true);
                            }
                            this.searchResultOpenTime = DateTime.MinValue;
                        }
                    }
                    else if ((DateTime.Now - this.nextActionAt).TotalSeconds > 1.0) {
                        if (this.uiInteraction.IsAddonReady("RetainerSell")) {
                            this.uiInteraction.OpenComparePrices();
                            this.nextActionAt = DateTime.Now;
                        }
                    }
                }
                else if (this.priceFetchTask.IsCompleted) {
                    this.ApplyPriceAndFinish();
                }
                break;
        }
    }

    private void ApplyPriceAndFinish() {
        var listing = this.currentListing;
        var fetchTask = this.priceFetchTask;

        if (listing == null || fetchTask == null) return;

        if (fetchTask.IsFaulted || fetchTask.IsCanceled) {
            this.logger.Error(fetchTask.Exception?.GetBaseException() ?? new Exception("Price fetch task was canceled."), $"[HybridAutomation] Price fetch failed for {listing.ItemName}. Aborting.");
            this.Abort();
            return;
        }

        var pricing = fetchTask.Result.FirstOrDefault(p => p.ItemId == listing.ItemId) ?? new MarketItemPricing { ItemId = listing.ItemId };
        var calcResult = this.priceCalculationService.CalculateTargetPrice(listing.ItemId, listing.PricePerUnit, pricing, listing.IsHq);

        this.uiInteraction.CloseItemSearchResult();

        bool isNewSale = listing.PricePerUnit == 0;

        string reasonKey = $"Reason_{calcResult.Reason}";
        string localizedReason = this.localization.Translate(reasonKey, calcResult.ContextData);
        if (localizedReason == reasonKey) localizedReason = calcResult.Reason.ToString();

        if (isNewSale && (calcResult.Action == PricingAction.CancelListing || (calcResult.Action == PricingAction.KeepPrice && calcResult.CalculatedPrice == 0))) {
            this.logger.Info($"[HybridAutomation] Loss prevention triggered for new sale. Aborting {listing.ItemName}.");
            this.uiInteraction.CloseUnexpectedWindows();

            var format = this.localization.Translate("Notification_Sale_Aborted") ?? "{0} sale aborted to prevent loss.";

            string fullMsg = $"{string.Format(format, listing.ItemName)}\n{localizedReason}";
            this.notificationService.ShowError("Marketeer", fullMsg);
        }
        else if (calcResult.Action == PricingAction.CancelListing) {
            this.logger.Info($"[HybridAutomation] Loss prevention triggered. Emitting cancellation request for {listing.ItemName}.");
            this.CancellationRequested?.Invoke(listing.ItemId);
        }
        else if (calcResult.Action == PricingAction.KeepPrice && !isNewSale) {
            this.logger.Info($"[HybridAutomation] Target price is identical or restricted. Keeping current price.");
            this.uiInteraction.CloseUnexpectedWindows();

            var format = this.localization.Translate("Notification_Price_Kept") ?? "{0} price kept at {1:N0}g.";

            string fullMsg = $"{string.Format(format, listing.ItemName, calcResult.CalculatedPrice)}\n{localizedReason}";
            this.notificationService.ShowWarning("Marketeer", fullMsg);
        }
        else {
            this.uiInteraction.SetPriceAndConfirm(calcResult.CalculatedPrice);

            this.listingTracker.RegisterPriceUpdate(listing.AssociatedRetainerId, listing.ItemId, calcResult.CalculatedPrice);
            this.logger.Info($"[HybridAutomation] Price natively updated to {calcResult.CalculatedPrice}.");

            var format = this.localization.Translate("Notification_Price_Updated") ?? "{0} updated to {1:N0}g.";

            string fullMsg = $"{string.Format(format, listing.ItemName, calcResult.CalculatedPrice)}\n{localizedReason}";
            this.notificationService.ShowSuccess("Marketeer", fullMsg);
        }

        this.guidanceService.ClearInstruction();
        this.IsActive = false;
        this.currentListing = null;
        this.priceFetchTask = null;
    }

    private void Abort() {
        this.IsActive = false;
        this.currentListing = null;
        this.priceFetchTask = null;
        this.uiInteraction.CloseUnexpectedWindows();
    }

    public void Dispose() {
        this.priceProvider.PricesUpdated -= this.OnPricesUpdated;
        this.framework.Update -= this.OnFrameworkUpdate;
    }
}