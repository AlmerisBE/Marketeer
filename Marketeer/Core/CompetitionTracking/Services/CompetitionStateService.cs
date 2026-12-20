using Marketeer.Core.CompetitionTracking.Contracts;
using Marketeer.UI.CompetitionTracking.Contracts;
using Marketeer.UI.CompetitionTracking.Models;
using System.Collections.Generic;
using System.Linq;

namespace Marketeer.Core.CompetitionTracking.Services;

public class CompetitionStateService : ICompetitionStateService, ICompetitionStateMutator {
    private readonly object stateLock = new();
    private volatile IReadOnlyList<UndercutItem> undercuts = new List<UndercutItem>();

    public IReadOnlyList<UndercutItem> GetUndercutItems() {
        return this.undercuts;
    }

    public void UpdateUndercuts(IEnumerable<UndercutItem> undercuts) {
        var snapshot = undercuts.ToList().AsReadOnly();
        lock (this.stateLock) {
            this.undercuts = snapshot;
        }
    }

    public void UpdateItemUndercuts(uint itemId, IEnumerable<UndercutItem> undercutsForItem) {
        var replacement = undercutsForItem.ToList();
        lock (this.stateLock) {
            var currentList = this.undercuts.Where(u => u.ItemId != itemId).ToList();
            currentList.AddRange(replacement);
            this.undercuts = currentList.AsReadOnly();
        }
    }
}