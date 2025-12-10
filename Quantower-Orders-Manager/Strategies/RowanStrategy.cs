using DivergentStrV0_1.OperationSystemAdv;
using DivergentStrV0_1.OperationSystemAdv.DDDCore;
using DivergentStrV0_1.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using TradingPlatform.BusinessLayer;

namespace DivergentStrV0_1.Strategies
{
    internal enum TradeAction
    {
        Buy,
        Sell,
        Close,
        Revert,
        Wait
    }

    internal enum TradeSignal
    {
        OpenBuy,
        OpenSell,
        CloseLong,
        CloseSell,
        Wait,
        Unknown
    }

    internal enum InternalExpositionSide
    {
        Long,
        Short,
        Both,
        Unexposed
    }

    internal class RowanStrategy : ConditionableBase<SlTpData>
    {

        private Indicator _atrIndicator;
        private Indicator _deltaBaseIndicator;
        private Indicator _slipageAtrIndicator;
        private int _maxOpen;
        private double _totalQuantity;
        private double _maxSessionLos;
        private double _startSessionLoss;        
        private bool _sessionClosed = false;
        private bool _strategyActive = true;
        private int _verbosityFreq = 0;
        private int _verbosityFreqCount = 0;
        private bool _loadAsync;
        private List<string> _logsEntry = new List<string>();
        private List<string> _logsExits = new List<string>();
        private int _entryMinConditions;
        private int _exitMinConditions;
        private readonly List<string> _entryLineNames = new List<string>();
        private readonly List<string> _exitLineNames = new List<string>();
        private double _lotQuantity;
        private InternalExpositionSide ExposeSide = InternalExpositionSide.Unexposed;
        private int ExposedCount = 0;
        private readonly int _exposureReconcileInterval;
        private int _exposureReconcileCountdown;

        // Offset entry configuration
        private readonly int _useOffsetEntry;
        private readonly int _useOffsetLimitOrders;
        private readonly double _offsetAtrMultiplier;
        private readonly Indicator _offsetAtrIndicator;

        // Pending entry state
        private enum ReversalStage
        {
            None,
            Pending,
            Flattening,
            Delay,
            Entering,
            Completed
        }

        private class PendingEntry
        {
            public Side Side { get; set; }
            public double TargetPrice { get; set; }
            public double OpenPrice { get; set; }
            public SlTpData MarketData { get; set; }
            public DateTime SignalTime { get; set; }
            public string LimitOrderId { get; set; }  // Track placed limit order
            public int PlacementBarIndex { get; set; }  // PHASE 4: Track bar when limit was placed for timeout
            public bool IsReversal { get; set; }
        }
        private PendingEntry _pendingEntry = null;
        private readonly HashSet<string> _slMissingAlerted = new HashSet<string>();
        private double _cachedPreviousLow = double.NaN;
        private double _cachedPreviousHigh = double.NaN;
        private double _cachedAtrInTicks = double.NaN;
        private bool _loggedPivotFallback = false;
        private bool _loggedAtrFallback = false;
        private bool _reversalBypassArmed = false;
        
        // CRITICAL FIX (RC2.2): Track when current trade is a reversal to prevent bypass token waste
        private bool _currentTradeIsReversal = false;
        
        // CRITICAL: Track reversal in progress - opposite entry waits for close confirmation
        private class ReversalPending
        {
            public Side TargetSide { get; set; }           // Which side to enter after close
            public SlTpData MarketData { get; set; }       // Market data snapshot for entry
            public HashSet<string> ClosingItemIds { get; set; }      // Item IDs we expect to close before reversing
            public HashSet<string> ClosingPositionIds { get; set; }  // Broker position IDs we expect to disappear
            public DateTime InitiatedTime { get; set; }    // When reversal started (for timeout)
            public int TickDelayRemaining { get; set; }
            public DateTime EarliestEntryTime { get; set; }
            public bool FlatConfirmed { get; set; }
            public ReversalStage Stage { get; set; } = ReversalStage.None;
        }
        private ReversalPending _reversalPending = null;
        private ReversalStage? _lastLoggedReversalStage = null;
        private readonly object _reversalLock = new object();
        private const int ReversalTickDelay = 50;
        private static readonly TimeSpan ReversalMinDelay = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan ItemHealthLogInterval = TimeSpan.FromSeconds(5);
        private const double SlPriceSyncToleranceMultiplier = 2.1;

        public bool AllowToTrade
        {
            //TODO: [DEBUG] Audit session loss guard to avoid false positives
            get
            {
                double realizedLoss;
                double floatingLoss;
                double totalLoss = GetSessionLoss(out realizedLoss, out floatingLoss);
                var maxLoss = totalLoss < 0 && Math.Abs(totalLoss) >= Math.Abs(_maxSessionLos);
                var sessionActive = StaticSessionManager.CurrentStatus == Status.Active;

                if (maxLoss || !sessionActive)
                    return false;
                else
                    return true;
            }
        }

        public RowanStrategy()
        {
        }

        private double GetSessionLoss(out double realizedLoss, out double floatingLoss)
        {
            realizedLoss = this.Metrics.NetProfit - this._startSessionLoss;
            floatingLoss = 0.0;

            if (this._manager != null)
            {
                foreach (var item in this._manager.Items)
                {
                    var position = item?.Position;
                    if (position?.NetPnL != null)
                        floatingLoss += position.NetPnL.Value;
                }
            }

            return realizedLoss + floatingLoss;
        }

        public RowanStrategy(Indicator DeltaBaseIndicator, Indicator atrsIndicator, int max_open, double totalquantity,
            double maxSessionLosUsd, int verbosity_frequency, int slipageAtrPeriod, double lotQuantity,
            int useOffsetEntry, int useOffsetLimitOrders, double offsetAtrMultiplier, int offsetAtrPeriod,
            int exposureReconcileInterval) : base()
        {

            this._atrIndicator = atrsIndicator;
            this._deltaBaseIndicator = DeltaBaseIndicator;
            this._maxOpen = max_open;
            AppLog.System("RowanStrategy", "Constructor", 
                $"Max open positions set to {max_open}");
            this._totalQuantity = totalquantity;
            this._maxSessionLos = maxSessionLosUsd;
            this._verbosityFreq = verbosity_frequency;
            this._slipageAtrIndicator = Core.Instance.Indicators.BuiltIn.ATR(slipageAtrPeriod, MaMode.SMA);
            this._lotQuantity = lotQuantity;
            
            // Offset entry configuration
            this._useOffsetEntry = useOffsetEntry;
            this._useOffsetLimitOrders = useOffsetLimitOrders;
            this._offsetAtrMultiplier = offsetAtrMultiplier;
            this._offsetAtrIndicator = Core.Instance.Indicators.BuiltIn.ATR(offsetAtrPeriod, MaMode.SMA);

            this._exposureReconcileInterval = Math.Max(0, exposureReconcileInterval);
            this._exposureReconcileCountdown = this._exposureReconcileInterval;
            
            // CRITICAL: Reversal completion handler
            // When a position closes, check if we're waiting for it (reversal)
            Core.Instance.PositionRemoved += (position) =>
            {
                lock (_reversalLock)
                {
                    var manager = this._manager as TpSlPositionManager;
                    var slStrategy = this.Strategy as RowanSlTpStrategy;
                    var affectedItems = manager?.Items
                        .OfType<TpSlItemPosition>()
                        .Where(item => string.Equals(item.PositionId, position.Id, StringComparison.Ordinal))
                        .ToList() ?? new List<TpSlItemPosition>();

                    if (affectedItems.Any())
                    {
                        AppLog.System("RowanStrategy", "PositionRemoved",
                            $"Broker removed position {position.Id}; clearing {affectedItems.Count} tracked item(s)");

                        foreach (var item in affectedItems)
                        {
                            item.SetPosition(null);
                            item.TryUpdateStatus(true);
                        }

                        manager?.PruneOrphanedItems();
                    }

                    if (_reversalPending == null)
                        return;

                    if (!string.Equals(position.Account?.Id, this.Account?.Id, StringComparison.OrdinalIgnoreCase))
                        return;

                    // Remove closed item IDs from pending reversal set
                    foreach (var itemId in affectedItems.Select(i => i.Id))
                    {
                        if (_reversalPending.ClosingItemIds.Remove(itemId))
                        {
                    AppLog.Trading("RowanStrategy", "ReversalProgress", 
                                $"Item {itemId} closed, {_reversalPending.ClosingItemIds.Count} remaining");
                            _slMissingAlerted.Remove(itemId);
                            slStrategy?.ClearTickResidual(itemId);
                        }
                    }

                    if (_reversalPending.ClosingPositionIds != null &&
                        _reversalPending.ClosingPositionIds.Remove(position.Id))
                    {
                        AppLog.Trading("RowanStrategy", "ReversalProgress",
                            $"Broker position {position.Id} removed, {_reversalPending.ClosingPositionIds.Count} remaining");
                    }

                    if (manager != null && _reversalPending.ClosingItemIds.Count > 0)
                    {
                        var remainingItemIds = manager.Items.OfType<TpSlItemPosition>().Select(it => it.Id).ToHashSet();
                        var resolved = _reversalPending.ClosingItemIds.Where(id => !remainingItemIds.Contains(id)).ToList();
                        foreach (var resolvedId in resolved)
                        {
                            _reversalPending.ClosingItemIds.Remove(resolvedId);
                            AppLog.Trading("RowanStrategy", "ReversalProgress",
                                $"Item {resolvedId} already cleared, {_reversalPending.ClosingItemIds.Count} remaining");
                            slStrategy?.ClearTickResidual(resolvedId);
                        }
                    }

                    if (_reversalPending.ClosingItemIds.Count == 0 &&
                        (_reversalPending.ClosingPositionIds == null || _reversalPending.ClosingPositionIds.Count == 0))
                    {
                        // Three-step reversal sequence:
                        // Step 1: Cancel all unfilled orders
                        int pendingBroker = _reversalPending.ClosingPositionIds?.Count ?? 0;
                        AppLog.Trading("RowanStrategy", "ReversalComplete", 
                            $"Step 1: Cancelling all unfilled orders (items={_reversalPending.ClosingItemIds.Count}, broker={pendingBroker})");
                        CancelAllUnfilledOrders("Reversal completion - final cleanup");
                        
                        // Step 2: Force close any remaining positions (should be none, but safety check)
                        AppLog.Trading("RowanStrategy", "ReversalComplete", 
                            "Step 2: Force closing any remaining positions");
                        ForceClosePositions(3);
                        
                        // Step 3: Verify complete flatness
                        AppLog.Trading("RowanStrategy", "ReversalComplete", 
                            "Step 3: Verifying complete flatness");
                        _reversalPending.Stage = ReversalStage.Delay;
                        LogReversalStage(_reversalPending.Stage, "PositionRemoved: cleanup complete");
                        if (VerifyCompletelyFlat(3))
                        {
                            _reversalPending.FlatConfirmed = true;
                            _reversalPending.TickDelayRemaining = ReversalTickDelay;
                            _reversalPending.EarliestEntryTime = DateTime.UtcNow + ReversalMinDelay;

                            AppLog.Trading("RowanStrategy", "ReversalComplete",
                                $"All three steps passed - waiting {ReversalTickDelay} tick(s) and {ReversalMinDelay.TotalMilliseconds:F0}ms before entering {_reversalPending.TargetSide}");
                            RefreshExposureTracking();
                        }
                        else
                        {
                            AppLog.Error("RowanStrategy", "ReversalComplete",
                                "Flatness verification failed after 3-step cleanup - aborting reversal");
                            LogReversalStage(ReversalStage.None, "PositionRemoved: flatness verification failed");
                            _reversalBypassArmed = false;
                            _reversalPending = null;
                        }
                    }
                }
            };
        }

        /// <summary>
        /// Pre-trade risk validation
        /// Checks max loss and max open positions before allowing trade
        /// </summary>
        private bool VerifyCompletelyFlat(int maxRetries = 3)
        {
            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                string attemptLabel = $"Attempt {attempt + 1}/{maxRetries}";

                // Check 1: Broker positions
                var brokerPositions = Core.Instance.Positions
                    .Where(p => SymbolsMatch(p.Symbol) && AccountMatches(p.Account))
                    .ToList();

                if (brokerPositions.Any())
                {
                    var positionSummary = string.Join(", ", brokerPositions.Select(p => $"{p.Id}:{p.Side}:{p.Quantity}"));
                    AppLog.System("RowanStrategy", "FlatnessCheck",
                        $"{attemptLabel}: broker positions still open ({positionSummary})");

                    if (attempt < maxRetries - 1)
                        System.Threading.Thread.Sleep(500); // INCREASED from 300ms to 500ms for Rithmic compatibility
                    continue;
                }

                // Check 2: Unfilled orders (including orphaned SL/TP)
                var ourOrders = Core.Instance.Orders
                    .Where(o => SymbolsMatch(o.Symbol) && AccountMatches(o.Account) &&
                               (o.Status == OrderStatus.Opened || o.Status == OrderStatus.PartiallyFilled))
                    .ToList();

                if (ourOrders.Any())
                {
                    var orderSummary = string.Join(", ",
                        ourOrders.Select(o => $"{o.Id}:{o.OrderType?.Name}@{o.Price:F2}/{o.TriggerPrice:F2}"));
                    AppLog.System("RowanStrategy", "FlatnessCheck",
                        $"{attemptLabel}: cancelling {ourOrders.Count} unfilled orders ({orderSummary})");

                    foreach (var order in ourOrders)
                    {
                        try
                        {
                            order.Cancel();
                        }
                        catch (Exception ex)
                        {
                            AppLog.Error("RowanStrategy", "OrderCancel", $"Failed to cancel {order.Id}: {ex.Message}");
                        }
                    }

                    if (attempt < maxRetries - 1)
                        System.Threading.Thread.Sleep(500); // INCREASED from 300ms to 500ms for Rithmic compatibility
                    continue;
                }

                // Check 3: Manager items - force prune and quit remaining items
                var manager = this._manager as TpSlPositionManager;
                manager?.PruneOrphanedItems();
                RefreshExposureTracking();

                int managerActiveCount = manager?.Items
                    .OfType<TpSlItemPosition>()
                    .Count(item => item.Status != PositionManagerStatus.Closed) ?? 0;

                // CRITICAL FIX (RC2.1): Force-quit any remaining manager items
                if (managerActiveCount > 0)
                {
                    var remainingItems = manager?.Items
                        .OfType<TpSlItemPosition>()
                        .Where(item => item.Status != PositionManagerStatus.Closed)
                        .ToList();

                    if (remainingItems != null && remainingItems.Any())
                    {
                        AppLog.System("RowanStrategy", "FlatnessCheck",
                            $"{attemptLabel}: force-quitting {remainingItems.Count} manager items");
                        
                        foreach (var item in remainingItems)
                        {
                            try
                            {
                                item.Quit();
                                AppLog.System("RowanStrategy", "ItemQuit", 
                                    $"Force-quit item {item.Id?.Substring(0, 8)} (Status={item.Status})");
                            }
                            catch (Exception ex)
                            {
                                AppLog.Error("RowanStrategy", "ItemQuit", 
                                    $"Failed to quit item {item.Id?.Substring(0, 8)}: {ex.Message}");
                            }
                        }

                        if (attempt < maxRetries - 1)
                            System.Threading.Thread.Sleep(500); // INCREASED from 300ms to 500ms
                        continue;
                    }
                }

                if (this.ExposedCount == 0)
                {
                    AppLog.Trading("RowanStrategy", "FlatnessCheck",
                        $"✅ {attemptLabel}: completely flat (managerActive={managerActiveCount}) - ready for reversal");
                    this.ExposedCount = 0;
                    this.ExposeSide = InternalExpositionSide.Unexposed;
                    EnsureExposureConsistency(false);
                    _reversalBypassArmed = true;
                    AppLog.System("RowanStrategy", "FlatnessCheck", "Reversal bypass token armed");
                    return true;
                }

                AppLog.System("RowanStrategy", "FlatnessCheck",
                    $"{attemptLabel}: local exposure still {this.ExposedCount} (managerActive={managerActiveCount})");

                if (attempt < maxRetries - 1)
                    System.Threading.Thread.Sleep(500); // INCREASED from 300ms to 500ms for Rithmic compatibility
            }

            AppLog.Error("RowanStrategy", "FlatnessCheck",
                $"Failed to achieve flatness after {maxRetries} attempts");
            return false;
        }

        private bool PreTradeRiskCheck(string context, bool isReversal = false)
        {
            // Check max session loss
            double realizedLoss;
            double floatingLoss;
            double totalLoss = GetSessionLoss(out realizedLoss, out floatingLoss);
            var maxLoss = totalLoss < 0 && Math.Abs(totalLoss) >= Math.Abs(_maxSessionLos);
            
            if (maxLoss)
            {
                AppLog.Error("RowanStrategy", "RiskCheck", 
                    $"{context}: Max session loss reached (${Math.Abs(totalLoss):F2}), blocking trade");
                return false;
            }

            // CRITICAL FIX (RC2.3): Prune orphaned items BEFORE exposure check
            var manager = this._manager as TpSlPositionManager;
            manager?.PruneOrphanedItems();

            // CRITICAL: Refresh exposure from broker IMMEDIATELY before check
            RefreshExposureTracking();
            
            // Verify count matches broker reality
            var brokerCount = Core.Instance.Positions
                .Where(p => SymbolsMatch(p.Symbol) && AccountMatches(p.Account))
                .GroupBy(p => p.Id)
                .Count();
            
            if (this.ExposedCount != brokerCount)
            {
                AppLog.System("RowanStrategy", "RiskCheck",
                    $"Exposure mismatch: Local={this.ExposedCount}, Broker={brokerCount}, using broker count");
                this.ExposedCount = brokerCount;
            }
            
            // PHASE 2: Reversal-aware max-open check
            // After verified flatness, allow ONE reversal entry to bypass max-open (but still enforce session/loss)
            bool reversalBypassAllowed = false;
            
            // CRITICAL FIX (RC2.2): Use _currentTradeIsReversal flag set by ComputeTradeAction
            if (_currentTradeIsReversal && _reversalBypassArmed)
                reversalBypassAllowed = true;
            
            lock (_reversalLock)
            {
                if (_reversalPending != null &&
                    _reversalPending.FlatConfirmed &&
                    (_reversalPending.Stage == ReversalStage.Delay || _reversalPending.Stage == ReversalStage.Entering) &&
                    context == "ReversalDelayedEntry")
                {
                    reversalBypassAllowed = true;
                }
            }
            
            // Check max open positions (bypass for verified-flat reversal entry)
            if (this.ExposedCount >= this._maxOpen && !reversalBypassAllowed)
            {
                AppLog.Trading("RowanStrategy", "RiskCheck", 
                    $"{context}: Max open positions reached ({this._maxOpen}), current={this.ExposedCount}, blocking trade");
                return false;
            }
            
            if (reversalBypassAllowed)
            {
                AppLog.Trading("RowanStrategy", "RiskCheck",
                    $"{context}: Reversal bypass active - allowing entry despite ExposedCount={this.ExposedCount}");
                _reversalBypassArmed = false;
            }
            
            // SUMMARY: Emit a compact summary of the risk gate evaluation
            double realizedDraw = realizedLoss < 0 ? -realizedLoss : 0;
            double floatingDraw = floatingLoss < 0 ? -floatingLoss : 0;
            double totalDraw = totalLoss < 0 ? -totalLoss : 0;

            AppLog.System("RowanStrategy", "RiskCheckSummary",
                $"{context}: SessionActive={StaticSessionManager.CurrentStatus==Status.Active}, RealizedLoss={realizedDraw:F2}, FloatingLoss={floatingDraw:F2}, TotalLoss={totalDraw:F2}, MaxLoss={Math.Abs(_maxSessionLos):F2}, Exposed={this.ExposedCount}/{this._maxOpen}, Bypass={reversalBypassAllowed}");

            return true;  // All checks passed
        }

        /// <summary>
        /// Refreshes exposure tracking from actual manager state
        /// Self-correcting method that derives exposure from real positions only
        /// </summary>
        private void RefreshExposureTracking()
        {
            EnsureExposureConsistency(false);
        }

        private void PeriodicExposureReconcile()
        {
            if (_exposureReconcileInterval <= 0)
                return;

            if (_exposureReconcileCountdown > 0)
                _exposureReconcileCountdown--;

            if (_exposureReconcileCountdown <= 0)
            {
                _exposureReconcileCountdown = _exposureReconcileInterval;
                EnsureExposureConsistency(true);
            }
        }

        private void EnsureExposureConsistency(bool allowPrune)
        {
            var manager = this._manager as TpSlPositionManager;
            if (manager == null)
            {
                this.ExposeSide = InternalExpositionSide.Unexposed;
                this.ExposedCount = 0;
                return;
            }

            // STEP 1: Get broker ground truth
            var brokerPositions = Core.Instance.Positions
                .Where(p => AccountMatches(p.Account) && SymbolsMatch(p.Symbol))
                .ToList();

            // De-duplicate by Position.Id (Rithmic may return duplicates)
            var uniquePositions = brokerPositions
                .GroupBy(p => p.Id)
                .Select(g => g.First())
                .ToList();

            double minLot = this.Symbol?.MinLot ?? 1.0;
            double netQty = uniquePositions.Sum(p => p.Quantity);
            int contractCount = (int)Math.Round(Math.Abs(netQty) / Math.Max(minLot, 1e-8));
            bool brokerFlat = Math.Abs(netQty) < Math.Max(minLot, 1e-8);

            // STEP 2: Reconcile manager items with broker positions
            var livePositionIds = uniquePositions.Select(p => p.Id).ToHashSet();
            var allItems = manager.Items.OfType<TpSlItemPosition>().ToList();

            // Items with positions that no longer exist in broker
            var orphanedItems = allItems
                .Where(item => !string.IsNullOrEmpty(item.PositionId) &&
                               !livePositionIds.Contains(item.PositionId))
                .ToList();

            if (orphanedItems.Any())
            {
                AppLog.System("RowanStrategy", "ExposureReconcile",
                    $"Found {orphanedItems.Count} orphaned items (positions no longer at broker)");

                foreach (var orphan in orphanedItems)
                {
                    orphan.SetPosition(null);  // Triggers ItemClosed → Removed from Items
                }

                // Refresh list after cleanup
                allItems = manager.Items.OfType<TpSlItemPosition>().ToList();
            }

            // Items with active positions
            var activeItems = allItems
                .Where(item => !string.IsNullOrEmpty(item.PositionId) &&
                               livePositionIds.Contains(item.PositionId))
                .ToList();

            // STEP 3: Handle duplicate items pointing to same Position.Id
            var itemsByPosition = activeItems
                .GroupBy(item => item.PositionId)
                .Where(g => g.Count() > 1)
                .ToList();

            foreach (var group in itemsByPosition)
            {
                AppLog.System("RowanStrategy", "ExposureReconcile",
                    $"Found {group.Count()} items for position {group.Key}, keeping newest");

                var itemsToKeep = group.OrderByDescending(i => i.EntryOrder?.LastUpdateTime ?? DateTime.MinValue).Take(1);
                var itemsToRemove = group.Except(itemsToKeep).ToList();

                foreach (var stale in itemsToRemove)
                {
                    stale.SetPosition(null);  // Triggers cleanup
                }
            }

            // STEP 4: Handle pruning if requested
            if (allowPrune && brokerFlat && allItems.Any())
            {
                AppLog.System("RowanStrategy", "ExposureReconcile",
                    $"Broker flat but manager has {allItems.Count} item(s) - pruning all");

                foreach (var item in allItems.ToList())
                {
                    item.SetPosition(null);
                    item.Quit();
                }

                manager.PruneOrphanedItems();
                allItems = manager.Items.OfType<TpSlItemPosition>().ToList();
                activeItems.Clear();
            }

            // STEP 5: Set accurate count (BROKER-BASED, not item-based)
            this.ExposedCount = contractCount;

            // STEP 6: Determine side exposure
            var hasLong = netQty > 0;
            var hasShort = netQty < 0;

            if (hasLong && hasShort)
                this.ExposeSide = InternalExpositionSide.Both;
            else if (hasLong)
                this.ExposeSide = InternalExpositionSide.Long;
            else if (hasShort)
                this.ExposeSide = InternalExpositionSide.Short;
            else
                this.ExposeSide = InternalExpositionSide.Unexposed;

            AppLog.System("RowanStrategy", "ExposureReconcile",
                $"Broker: {contractCount} contracts ({netQty:F2} qty), Manager: {activeItems.Count} items, Exposed: {ExposedCount}, Side: {ExposeSide}, BrokerPositions: {uniquePositions.Count}");
        }

        private bool AccountMatches(Account account)
        {
            if (account == null || this.Account == null)
                return false;

            return string.Equals(account.Id, this.Account.Id, StringComparison.OrdinalIgnoreCase);
        }

        private bool SymbolsMatch(Symbol candidate)
        {
            if (candidate == null || this.Symbol == null)
                return false;

            if (candidate == this.Symbol)
                return true;

            if (string.Equals(candidate.Id, this.Symbol.Id, StringComparison.OrdinalIgnoreCase))
                return true;

            if (string.Equals(candidate.Name, this.Symbol.Name, StringComparison.OrdinalIgnoreCase))
                return true;

            if (!string.IsNullOrEmpty(this.Symbol.Name) && !string.IsNullOrEmpty(candidate.Name))
            {
                if (candidate.Name.StartsWith(this.Symbol.Name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public void ConfigureConditions(IEnumerable<string> entryLineNames, int entryMinConditions,
                                        IEnumerable<string> exitLineNames, int exitMinConditions)
        { 
            _entryMinConditions = Math.Max(0, entryMinConditions);
            _exitMinConditions = Math.Max(0, exitMinConditions);

            _entryLineNames.Clear();
            if (entryLineNames != null)
                _entryLineNames.AddRange(entryLineNames.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

            _exitLineNames.Clear();
            if (exitLineNames != null)
                _exitLineNames.AddRange(exitLineNames.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));
        }

        private static bool TryGetLineValue(Indicator ind, string name, out double value)
        {
            try
            {
                foreach (var ls in ind.LinesSeries)
                {
                    if (string.Equals(ls.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = ls.GetValue(offset:1);
                        return true;
                    }
                }
            }
            catch { }
            value = 0.0;
            return false;
        }

        private double GetLineValueByNameAny(string name, bool isEntry, bool allowLogging)
        {
            if (TryGetLineValue(this._atrIndicator, name, out var v1)) 
            {
                string log = v1 > 0 ? "buy" : v1 == 0 ? "wait" : "sell";
                if (allowLogging && isEntry)
                    this._logsEntry.Add($"Line {name} value: {log}");
                else if (allowLogging)
                    this._logsExits.Add($"Line {name} value: {log}");
                return v1;
            }
            if (TryGetLineValue(this._deltaBaseIndicator, name, out var v2))
            {
                string log2 = v2 > 0 ? "buy" : v2 == 0 ? "wait" : "sell";
                if (allowLogging && isEntry)
                    this._logsEntry.Add($"Line {name} value: {log2}");
                else if (allowLogging)
                    this._logsExits.Add($"Line {name} value: {log2}");
                return v2;
            }
            
            // CRITICAL FIX (RA5.1): Log when line name not found (diagnostic for "no signals" issues)
            if (allowLogging)
            {
                string context = isEntry ? "Entry" : "Exit";
                AppLog.System("RowanStrategy", "LineNotFound",
                    $"⚠️ {context} line '{name}' not found in any indicator - returning 0 (WAIT signal)");
            }
            
            return 0.0;
        }

        /// <summary>
        /// CRITICAL FIX (RA5.1): Validate and log all indicator line names at startup
        /// Helps debug "no signals" issues by showing available vs configured line names
        /// </summary>
        private void ValidateIndicatorLineNames()
        {
            try
            {
                // Log all available ATR indicator lines
                var atrLines = new List<string>();
                if (this._atrIndicator?.LinesSeries != null)
                {
                    foreach (var line in this._atrIndicator.LinesSeries)
                    {
                        if (!string.IsNullOrWhiteSpace(line.Name))
                            atrLines.Add(line.Name);
                    }
                }

                // Log all available Delta indicator lines
                var deltaLines = new List<string>();
                if (this._deltaBaseIndicator?.LinesSeries != null)
                {
                    foreach (var line in this._deltaBaseIndicator.LinesSeries)
                    {
                        if (!string.IsNullOrWhiteSpace(line.Name))
                            deltaLines.Add(line.Name);
                    }
                }

                // Log available lines
                AppLog.System("RowanStrategy", "IndicatorValidation",
                    $"ATR Indicator available lines ({atrLines.Count}): {string.Join(", ", atrLines)}");
                AppLog.System("RowanStrategy", "IndicatorValidation",
                    $"Delta Indicator available lines ({deltaLines.Count}): {string.Join(", ", deltaLines)}");

                // Validate entry line names
                var missingEntryLines = new List<string>();
                foreach (var configuredName in _entryLineNames)
                {
                    bool foundInAtr = atrLines.Any(name => string.Equals(name, configuredName, StringComparison.OrdinalIgnoreCase));
                    bool foundInDelta = deltaLines.Any(name => string.Equals(name, configuredName, StringComparison.OrdinalIgnoreCase));
                    
                    if (!foundInAtr && !foundInDelta)
                    {
                        missingEntryLines.Add(configuredName);
                    }
                }

                // Validate exit line names
                var missingExitLines = new List<string>();
                foreach (var configuredName in _exitLineNames)
                {
                    bool foundInAtr = atrLines.Any(name => string.Equals(name, configuredName, StringComparison.OrdinalIgnoreCase));
                    bool foundInDelta = deltaLines.Any(name => string.Equals(name, configuredName, StringComparison.OrdinalIgnoreCase));
                    
                    if (!foundInAtr && !foundInDelta)
                    {
                        missingExitLines.Add(configuredName);
                    }
                }

                // Report validation results
                if (_entryLineNames.Count > 0)
                {
                    AppLog.System("RowanStrategy", "IndicatorValidation",
                        $"Entry configured lines ({_entryLineNames.Count}): {string.Join(", ", _entryLineNames)}");
                }

                if (_exitLineNames.Count > 0)
                {
                    AppLog.System("RowanStrategy", "IndicatorValidation",
                        $"Exit configured lines ({_exitLineNames.Count}): {string.Join(", ", _exitLineNames)}");
                }

                // Warn about missing lines
                if (missingEntryLines.Count > 0)
                {
                    AppLog.Error("RowanStrategy", "IndicatorValidation",
                        $"⚠️ WARNING: {missingEntryLines.Count} entry line(s) NOT FOUND in indicators: {string.Join(", ", missingEntryLines)}");
                    AppLog.Error("RowanStrategy", "IndicatorValidation",
                        "⚠️ These lines will ALWAYS return 0 (WAIT signal), preventing entry conditions from firing!");
                }

                if (missingExitLines.Count > 0)
                {
                    AppLog.Error("RowanStrategy", "IndicatorValidation",
                        $"⚠️ WARNING: {missingExitLines.Count} exit line(s) NOT FOUND in indicators: {string.Join(", ", missingExitLines)}");
                    AppLog.Error("RowanStrategy", "IndicatorValidation",
                        "⚠️ These lines will ALWAYS return 0 (WAIT signal), preventing exit conditions from firing!");
                }

                // Report validation success
                if (missingEntryLines.Count == 0 && missingExitLines.Count == 0)
                {
                    AppLog.System("RowanStrategy", "IndicatorValidation",
                        $"✅ All configured line names validated successfully ({_entryLineNames.Count} entry, {_exitLineNames.Count} exit)");
                }

                // Additional diagnostic info
                AppLog.System("RowanStrategy", "IndicatorValidation",
                    $"Entry min conditions: {_entryMinConditions}, Exit min conditions: {_exitMinConditions}");
            }
            catch (Exception ex)
            {
                AppLog.Error("RowanStrategy", "IndicatorValidation",
                    $"Failed to validate indicator line names: {ex.Message}");
            }
        }

        public override void Init(HistoryRequestParameters req, Account account, bool loadAsync = false, string description = "", bool allowHeavyMetrics = false)
        {
            this.ManagerChoice = ManagerType.PositionBased;
            base.Init(req, account, loadAsync, description, allowHeavyMetrics);
            StaticSessionManager.Initialize(this.HistoryProvider);
            StaticSessionManager.TradeSessionsStatusChanged += StaticSessionManager_TradeSessionsStatusChanged;
            this._loadAsync = loadAsync;

            if (StaticSessionManager.CurrentStatus == Status.Active)
            {
                this._startSessionLoss = this.Metrics.NetProfit;
                this._sessionClosed = false;
            }

            if (!this._loadAsync)
            {
                this.HistoryProvider.HistoricalData.AddIndicator(this._atrIndicator);
                this.HistoryProvider.HistoricalData.AddIndicator(this._deltaBaseIndicator);
                this.HistoryProvider.HistoricalData.AddIndicator(this._slipageAtrIndicator);
                
                // Add offset ATR indicator
                if (this._useOffsetEntry != 0)
                    this.HistoryProvider.HistoricalData.AddIndicator(this._offsetAtrIndicator);
                
                // CRITICAL FIX (RA5.1): Validate indicator line names at startup
                ValidateIndicatorLineNames();
            }

        }
        public override void OnVolumeDataReady()
        {
            base.OnVolumeDataReady();

            //TODO: [DEBUG] Verify async volume callbacks reattach indicators safely
            if (this._loadAsync)
            {
                if (this._atrIndicator.Count == 0)
                    this.HistoryProvider.HistoricalData.AddIndicator(this._atrIndicator);
                if (this._deltaBaseIndicator.Count == 0)
                    this.HistoryProvider.HistoricalData.AddIndicator(this._deltaBaseIndicator);
                if (this._slipageAtrIndicator.Count == 0)
                    this.HistoryProvider.HistoricalData.AddIndicator(this._slipageAtrIndicator);
                    
                // Add offset ATR in async mode
                if (this._useOffsetEntry != 0 && this._offsetAtrIndicator.Count == 0)
                    this.HistoryProvider.HistoricalData.AddIndicator(this._offsetAtrIndicator);
                
                // CRITICAL FIX (RA5.1): Validate indicator line names after async indicators load
                ValidateIndicatorLineNames();
            }

        }

        private void StaticSessionManager_TradeSessionsStatusChanged(object sender, Status e)
        {
            if (e == Status.Active)
            {
                //TODO: [DEBUG] Reset session loss baseline when status becomes Active
                this._startSessionLoss = this.Metrics.NetProfit;
                this._sessionClosed = false;
            }
        }

        protected override List<HistoryUpdAteType> GetUpdateTypes()
        {
            var types = new List<HistoryUpdAteType> { HistoryUpdAteType.NewItem };
            
            // ALWAYS subscribe to ticks for trailing SL validation
                types.Add(HistoryUpdAteType.UpdateItem);
                
            return types;
        }

        public override void Dispose()
        {
            ClearPendingEntry("Strategy disposal");
            
            StaticSessionManager.TradeSessionsStatusChanged -= StaticSessionManager_TradeSessionsStatusChanged;
            this._atrIndicator.Dispose();
            this._deltaBaseIndicator.Dispose();
            this._slipageAtrIndicator.Dispose();
            
            if (this._useOffsetEntry != 0)
                this._offsetAtrIndicator?.Dispose();

            base.Dispose();
        }

        public override double SetQuantity()
        {
            if (this._lotQuantity > 0)
            {
                try
                {
                    // CRITICAL: Check if historical data is available before accessing
                    if (this.HistoryProvider?.HistoricalData == null || this.HistoryProvider.HistoricalData.Count == 0)
                    {
                        AppLog.System("RowanStrategy", "SetQuantity", "Historical data not ready yet - using lot quantity directly");
                        return this._lotQuantity > 0 ? this._lotQuantity : 1.0;
                    }
                    
                    return this._lotQuantity * this.Symbol.LotSize * this.HistoryProvider.HistoricalData[0][PriceType.Close];
                }
                catch (Exception ex)
                {
                    AppLog.Error("RowanStrategy", "SetQuantityFailed", 
                        $"Failed to compute lot-based quantity: {ex.Message}, fallback to lot quantity directly");
                    return this._lotQuantity > 0 ? this._lotQuantity : 1.0;
                }
            }
            else
                return this._totalQuantity / this._maxOpen;
        }

        protected override double CalculateContractQuantity()
        {
            if (this._lotQuantity > 0)
                return this.RoundQuantity(this._lotQuantity);

            return base.CalculateContractQuantity();
        }
        private void ProcessHistoryUpdate(HistoryEventArgs e, HistoryUpdAteType updateType)
        {
            //TODO: [DEBUG] Review market data payload completeness before trading decisions
            this._logsEntry.Clear();
            this._logsExits.Clear();

            // PHASE 1: CRITICAL - Refresh exposure from broker truth EVERY TICK
            // This must happen before any trading decisions to ensure accurate position counts
            RefreshExposureTracking();
            
            // Periodic deep reconciliation (less frequent, more invasive)
            PeriodicExposureReconcile();

            //TODO: [DEBUG] Detect duplicate indicator registrations triggered by history provider bug

            if (this._atrIndicator.Count == 0)
                this.HistoryProvider.HistoricalData.AddIndicator(this._atrIndicator);
            if (this._deltaBaseIndicator.Count == 0)
                this.HistoryProvider.HistoricalData.AddIndicator(this._deltaBaseIndicator);
            if (this._slipageAtrIndicator.Count == 0)
                this.HistoryProvider.HistoricalData.AddIndicator(this._slipageAtrIndicator);
            if (this._useOffsetEntry != 0 && this._offsetAtrIndicator.Count == 0)
                this.HistoryProvider.HistoricalData.AddIndicator(this._offsetAtrIndicator);

            //TODO: [DEBUG] Guard against unexpected history event payload shapes
            if (e == null)
            {
                AppLog.Error("RowanStrategy", "UpdateCasting", "Rowan Strategy error at Update casting");
                AppLog.Error("RowanStrategy", "StrategyState", "Strategy Will be Disabled");
                this.ForceClosePositions(5);
                this._strategyActive = false;
                return;
            }

            bool isBarClose = updateType == HistoryUpdAteType.NewItem;

            HistoryItem item = (HistoryItem)e.HistoryItem;
            
            // CRITICAL: Update session manager FIRST - must run every Update() regardless of any other logic
            StaticSessionManager.Update(item);
            
            // PHASE 4: Defensive session registration (handles stop/restart)
            // Re-register Trade sessions if cleared
            if (StaticSessionManager.TradeSessions.Count == 0)
            {
                foreach (var sv in InMarketUtc.Build())
                    StaticSessionManager.AddSession(sv, Utils.SessionType.Trade);
            }
            
            // PHASE 4: Re-register Target sessions if cleared (needed for dynamic TP)
            if (StaticSessionManager.TargetSessions.Count == 0)
            {
                foreach (var sv in OffMarketUtc.Build())
                    StaticSessionManager.AddSession(sv, Utils.SessionType.Target);
            }

            // Ensure newly registered sessions have current status
            StaticSessionManager.Update(item);

            // PHASE 3: Continuous tick-level SL/TP discovery and validation
            // Run on EVERY tick (UpdateItem) and bar close (NewItem)
            if (this._manager is TpSlPositionManager discoveryManager)
            {
                var allItems = discoveryManager.Items
                    .OfType<TpSlItemPosition>()
                    .Where(it => it.EntryOrder != null && it.Status != PositionManagerStatus.Closed)
                    .ToList();
                
                foreach (var bundleItem in allItems)
                {
                    try
                    {
                        DateTime nowUtc = DateTime.UtcNow;
                        discoveryManager.EnsureChildOrders(bundleItem);

                        var previousHealth = bundleItem.LastHealthCheckUtc;
                        bundleItem.LastHealthCheckUtc = nowUtc;

                        // PHASE 5: Fast-path discovery using Position.StopLoss/TakeProfit (API docs)
                        // Attempt direct bind from Position if available before scanning orders
                        if (bundleItem.Position != null)
                        {
                            if (string.IsNullOrEmpty(bundleItem.StopLossOrderId) && bundleItem.Position.StopLoss != null)
                            {
                                bundleItem.StopLossOrderId = bundleItem.Position.StopLoss.Id;
                                bundleItem.SlOrderValidated = true;
                                if (!double.IsNaN(bundleItem.Position.StopLoss.TriggerPrice))
                                    bundleItem.ExpectedSlPrice = bundleItem.Position.StopLoss.TriggerPrice;
                                AppLog.System("RowanStrategy", "SlFastPath",
                                    $"✅ Discovered SL via Position.StopLoss for item {bundleItem.Id}");
                            }
                            
                            if (string.IsNullOrEmpty(bundleItem.TakeProfitOrderId) && bundleItem.Position.TakeProfit != null)
                            {
                                bundleItem.TakeProfitOrderId = bundleItem.Position.TakeProfit.Id;
                                bundleItem.TpOrderValidated = true;
                                if (!double.IsNaN(bundleItem.Position.TakeProfit.Price))
                                    bundleItem.ExpectedTpPrice = bundleItem.Position.TakeProfit.Price;
                                AppLog.System("RowanStrategy", "TpFastPath",
                                    $"✅ Discovered TP via Position.TakeProfit for item {bundleItem.Id}");
                            }
                        }

                        var slOrder = bundleItem.GetStopLossOrder(this.Symbol);
                        if (slOrder == null)
                        {
                            if (previousHealth == DateTime.MinValue || (nowUtc - previousHealth) >= ItemHealthLogInterval)
                            {
                                AppLog.System("RowanStrategy", "SlHealth",
                                    $"⚠️ SL still missing for item {bundleItem.Id} (PosId={bundleItem.PositionId ?? "-"})");
                            }
                        }
                        else
                        {
                            double brokerSl = slOrder.TriggerPrice;
                            double expectedSl = bundleItem.ExpectedSlPrice;
                            double diffTicks = (this.Symbol != null && !double.IsNaN(expectedSl))
                                ? this.Symbol.CalculateTicks(expectedSl, brokerSl)
                                : double.NaN;

                            if (double.IsNaN(diffTicks) || Math.Abs(diffTicks) > 0.25)
                            {
                                AppLog.System("RowanStrategy", "SlRecon",
                                    $"Item {bundleItem.Id}: Expected SL={expectedSl:F2}, Broker SL={brokerSl:F2}, Δticks={(double.IsNaN(diffTicks) ? "N/A" : diffTicks.ToString("F2"))}");
                            }
                        }
                        
                        if (slOrder != null)
                        {
                            double tolerance = (this.Symbol?.TickSize ?? 0.25) * SlPriceSyncToleranceMultiplier;
                            if (!double.IsNaN(bundleItem.ExpectedSlPrice) && Math.Abs(slOrder.TriggerPrice - bundleItem.ExpectedSlPrice) > tolerance)
                            {
                                bundleItem.ExpectedSlPrice = slOrder.TriggerPrice;
                                AppLog.System("RowanStrategy", "SlHealth",
                                    $"Resync SL expected price for item {bundleItem.Id}: {bundleItem.ExpectedSlPrice:F2}");
                            }
                        }

                        // Discover missing SL order by price proximity
                        if (string.IsNullOrEmpty(bundleItem.StopLossOrderId) && !double.IsNaN(bundleItem.ExpectedSlPrice))
                        {
                            var proximitySlOrder = Core.Instance.Orders.FirstOrDefault(o =>
                                o.OrderType?.Behavior == OrderTypeBehavior.Stop &&
                                Math.Abs(o.TriggerPrice - bundleItem.ExpectedSlPrice) < this.Symbol.TickSize * 2 &&
                                (o.Status == OrderStatus.Opened || o.Status == OrderStatus.PartiallyFilled)
                            );
                            
                            if (proximitySlOrder != null)
                            {
                                bundleItem.StopLossOrderId = proximitySlOrder.Id;
                                bundleItem.SlOrderValidated = true;
                                AppLog.System("TpSlPositionManager", "TickDiscovery",
                                    $"✅ Discovered SL order {proximitySlOrder.Id} at {proximitySlOrder.TriggerPrice:F2} for bundleItem {bundleItem.Id}");
                            }
                        }
                        
                        // Discover missing TP order by price proximity
                        if (string.IsNullOrEmpty(bundleItem.TakeProfitOrderId) && !double.IsNaN(bundleItem.ExpectedTpPrice))
                        {
                            var tpOrder = Core.Instance.Orders.FirstOrDefault(o =>
                                o.OrderType?.Behavior == OrderTypeBehavior.Limit &&
                                Math.Abs(o.Price - bundleItem.ExpectedTpPrice) < this.Symbol.TickSize * 2 &&
                                (o.Status == OrderStatus.Opened || o.Status == OrderStatus.PartiallyFilled)
                            );
                            
                            if (tpOrder != null)
                            {
                                bundleItem.TakeProfitOrderId = tpOrder.Id;
                                bundleItem.TpOrderValidated = true;
                                AppLog.System("TpSlPositionManager", "TickDiscovery",
                                    $"✅ Discovered TP order {tpOrder.Id} at {tpOrder.Price:F2} for bundleItem {bundleItem.Id}");
                            }
                        }
                        
                        // Validate SL order still exists and matches expected price
                        if (!string.IsNullOrEmpty(bundleItem.StopLossOrderId) && bundleItem.Position != null)
                        {
                            var trackedSlOrder = Core.Instance.Orders.FirstOrDefault(o => o.Id == bundleItem.StopLossOrderId);
                            
                            if (trackedSlOrder == null)
                            {
                                // SL order missing - check if position still active
                                var posStillActive = Core.Instance.Positions.Any(p => p.Id == bundleItem.PositionId);
                                
                                if (posStillActive)
                                {
                                    AppLog.Error("RowanStrategy", "SlValidation",
                                        $"⚠️ CRITICAL: Position {bundleItem.PositionId} active but SL order {bundleItem.StopLossOrderId} missing!");
                                    
                                    // Emergency: close position immediately
                                    try
                                    {
                                        bundleItem.Position?.Close();
                                        AppLog.Trading("RowanStrategy", "SlValidation", 
                                            $"Emergency close sent for position {bundleItem.PositionId}");
                                    }
                                    catch (Exception ex)
                                    {
                                        AppLog.Error("RowanStrategy", "SlValidation", 
                                            $"Emergency close failed: {ex.Message}");
                                    }
                                }
                                else
                                {
                                    // SL filled naturally, clear the ID
                                    bundleItem.StopLossOrderId = null;
                                }
                            }
                            else if (!double.IsNaN(bundleItem.ExpectedSlPrice))
                            {
                                // Verify price matches expectation (detect broker modifications)
                                double priceDiff = Math.Abs(trackedSlOrder.TriggerPrice - bundleItem.ExpectedSlPrice);
                                if (priceDiff > this.Symbol.TickSize)
                                {
                                    AppLog.System("RowanStrategy", "SlValidation",
                                        $"SL price drift: Expected {bundleItem.ExpectedSlPrice:F2}, Actual {trackedSlOrder.TriggerPrice:F2} - syncing");
                                    bundleItem.ExpectedSlPrice = trackedSlOrder.TriggerPrice;  // Sync local state
                                }
                            }
                        }
                        
                        // Validate TP order still exists
                        if (!string.IsNullOrEmpty(bundleItem.TakeProfitOrderId) && bundleItem.Position != null)
                        {
                            var tpOrder = Core.Instance.Orders.FirstOrDefault(o => o.Id == bundleItem.TakeProfitOrderId);
                            
                            if (tpOrder == null)
                            {
                                var posStillActive = Core.Instance.Positions.Any(p => p.Id == bundleItem.PositionId);
                                
                                if (posStillActive)
                                {
                                    AppLog.System("RowanStrategy", "TpValidation",
                                        $"⚠️ Position {bundleItem.PositionId} active but TP order {bundleItem.TakeProfitOrderId} missing (likely filled)");
                                }
                                
                                // Clear the ID
                                bundleItem.TakeProfitOrderId = null;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("RowanStrategy", "TickValidation", 
                            $"Failed to validate bundleItem {bundleItem.Id}: {ex.Message}");
                    }
                }
            }

            // PHASE 2: TICK-BASED SL TRAILING (CRITICAL FIX)
            // This section trails SL on EVERY TICK when position is open and SL exists
            // Previously, SL was never being updated, causing it to remain static
            double currentBarPrice = double.NaN;
            double previousLow = double.NaN;
            double previousHigh = double.NaN;
            double atrInTicks = double.NaN;

            try
            {
                currentBarPrice = item[PriceType.Open];
            }
            catch
            {
                currentBarPrice = double.NaN;
            }

            if (double.IsNaN(currentBarPrice))
            {
                try { currentBarPrice = item[PriceType.Close]; }
                catch { currentBarPrice = double.NaN; }
            }

            if (double.IsNaN(currentBarPrice))
            {
                try { currentBarPrice = item[PriceType.Last]; }
                catch { currentBarPrice = double.NaN; }
            }

            double rawPrevLow = double.NaN;
            double rawPrevHigh = double.NaN;
            try
            {
                var history = this.HistoryProvider?.HistoricalData;
                if (history != null && history.Count > 1)
                {
                    rawPrevLow = history[1][PriceType.Low];
                    rawPrevHigh = history[1][PriceType.High];
                }
            }
            catch
            {
                rawPrevLow = double.NaN;
                rawPrevHigh = double.NaN;
            }

            bool pivotFallbackUsed = false;

            if (!double.IsNaN(rawPrevLow) && rawPrevLow > 0)
            {
                previousLow = rawPrevLow;
                _cachedPreviousLow = rawPrevLow;
                _loggedPivotFallback = false;
            }
            else if (!double.IsNaN(_cachedPreviousLow))
            {
                previousLow = _cachedPreviousLow;
                pivotFallbackUsed = true;
            }
            else
            {
                previousLow = double.NaN;
            }

            if (!double.IsNaN(rawPrevHigh) && rawPrevHigh > 0)
            {
                previousHigh = rawPrevHigh;
                _cachedPreviousHigh = rawPrevHigh;
                _loggedPivotFallback = false;
            }
            else if (!double.IsNaN(_cachedPreviousHigh))
            {
                previousHigh = _cachedPreviousHigh;
                pivotFallbackUsed = true;
            }
            else
            {
                previousHigh = double.NaN;
            }

            if (pivotFallbackUsed && !_loggedPivotFallback)
            {
                AppLog.System("RowanStrategy", "PivotCache",
                    $"Using cached pivot values (High={_cachedPreviousHigh:F2}, Low={_cachedPreviousLow:F2})");
                _loggedPivotFallback = true;
            }

            atrInTicks = double.NaN;
            try
            {
                if (this.Symbol != null && this._slipageAtrIndicator != null)
                {
                    double atrValue = double.NaN;

                    try
                    {
                        if (this._slipageAtrIndicator.Count > 1)
                            atrValue = this._slipageAtrIndicator.GetValue(1);
                        else if (this._slipageAtrIndicator.Count > 0)
                            atrValue = this._slipageAtrIndicator.GetValue();
                    }
                    catch
                    {
                        atrValue = double.NaN;
                    }

                    if (!double.IsNaN(atrValue))
                    {
                        double priceForTicks = currentBarPrice;
                        if (double.IsNaN(priceForTicks))
                        {
                            try { priceForTicks = item[PriceType.Close]; }
                            catch { priceForTicks = double.NaN; }
                        }

                        if (!double.IsNaN(priceForTicks))
                            atrInTicks = Math.Abs(this.Symbol.CalculateTicks(priceForTicks, priceForTicks + atrValue));
                    }
                }
            }
            catch
            {
                atrInTicks = double.NaN;
            }

            if (!double.IsNaN(atrInTicks) && atrInTicks > 0)
            {
                _cachedAtrInTicks = atrInTicks;
                _loggedAtrFallback = false;
            }
            else if (!double.IsNaN(_cachedAtrInTicks))
            {
                atrInTicks = _cachedAtrInTicks;
                if (!_loggedAtrFallback)
                {
                    AppLog.System("RowanStrategy", "AtrCache",
                        $"Using cached ATR ticks {_cachedAtrInTicks:F2}");
                    _loggedAtrFallback = true;
                }
            }

            if (double.IsNaN(atrInTicks) || atrInTicks < 0)
                atrInTicks = 0.0;

            // PHASE 2: Execute SL Trailing on EVERY TICK for all open positions
            if (this._manager is TpSlPositionManager trailingManager && this.Strategy != null && !double.IsNaN(currentBarPrice))
            {
                // Determine SL mode to control update frequency
                var slStrategy = this.Strategy as RowanSlTpStrategy;
                var slMode = slStrategy?.SlModeType ?? SlMode.PreviousCandle;

                var activeItems = trailingManager.Items
                    .OfType<TpSlItemPosition>()
                    .Where(it => it.Status != PositionManagerStatus.Closed &&
                                 (!string.IsNullOrEmpty(it.StopLossOrderId) || !double.IsNaN(it.ExpectedSlPrice)))
                    .ToList();

                foreach (var trailingItem in activeItems)
                {
                    try
                    {
                        var slOrder = trailingItem.GetStopLossOrder(this.Symbol);
                        if (slOrder == null)
                        {
                            if (!double.IsNaN(trailingItem.ExpectedSlPrice) && _slMissingAlerted.Add(trailingItem.Id))
                            {
                                AppLog.System("RowanStrategy", "SlTrailPrereq",
                                    $"Stop-loss missing for item {trailingItem.Id.Substring(0, 8)} (expected {trailingItem.ExpectedSlPrice:F2})");
                            }
                            continue;  // No SL to trail
                        }
                        else
                        {
                            _slMissingAlerted.Remove(trailingItem.Id);
                        }

                        double currentSlPrice = slOrder.TriggerPrice;

                        if (slMode == SlMode.PreviousCandle && !isBarClose)
                        {
                            if (!ShouldTrailPreviousCandleIntrabar(trailingItem, currentBarPrice, currentSlPrice, slStrategy))
                                continue;
                        }

                        // Prepare market data for trailing calculation
                        var marketData = new SlTpData
                        {
                            Symbol = this.Symbol,
                            currentPrice = currentBarPrice,
                            PreviousLow = previousLow,
                            PreviousHigh = previousHigh,
                            AtrInTicks = atrInTicks,
                            SlTriggerPrice = currentSlPrice
                        };

                        // Calculate what the new SL should be
                        var updateSlFunc = this.Strategy.UpdateSl(marketData, trailingItem);
                        double proposedSlPrice = updateSlFunc(currentSlPrice);

                        // Only proceed if SL actually needs to move (favorable direction only)
                        bool shouldUpdate = false;
                        if (trailingItem.Side == Side.Buy && proposedSlPrice > currentSlPrice)
                            shouldUpdate = true;  // Long: SL moves up
                        else if (trailingItem.Side == Side.Sell && proposedSlPrice < currentSlPrice)
                            shouldUpdate = true;  // Short: SL moves down

                        if (shouldUpdate && Math.Abs(proposedSlPrice - currentSlPrice) > this.Symbol.TickSize * 0.1)
                        {
                            // Round to tick size
                            proposedSlPrice = Math.Round(proposedSlPrice / this.Symbol.TickSize) * this.Symbol.TickSize;

                            AppLog.Trading("RowanStrategy", "SlTrailTick",
                                $"Item {trailingItem.Id.Substring(0, 8)}: SL trailing {currentSlPrice:F2} → {proposedSlPrice:F2} (Δ{Math.Abs(this.Symbol.CalculateTicks(currentSlPrice, proposedSlPrice)):F1}t), Price={currentBarPrice:F2}");

                            // Send update to broker via TpSlPositionManager
                            trailingManager.UpdateSl(trailingItem, proposedSlPrice);

                            // Update expected price for tracking
                            trailingItem.ExpectedSlPrice = proposedSlPrice;
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("RowanStrategy", "SlTrailTick",
                            $"Failed to trail SL for item {trailingItem.Id}: {ex.Message}");
                    }
                }
            }

            ReversalPending pendingToExecute = null;
            lock (_reversalLock)
            {
                if (_reversalPending != null)
                {
                    // Tick-by-tick flatness probe while reversal is pending
                    if (!_reversalPending.FlatConfirmed)
                    {
                        bool isFlat = VerifyCompletelyFlat(1);
                        if (isFlat)
                        {
                            _reversalPending.FlatConfirmed = true;
                            _reversalPending.Stage = ReversalStage.Delay;
                            _reversalPending.TickDelayRemaining = ReversalTickDelay;
                            _reversalPending.EarliestEntryTime = DateTime.UtcNow + ReversalMinDelay;
                            LogReversalStage(_reversalPending.Stage, "Tick probe flatness confirmed");
                        }
                        else
                        {
                            AppLog.System("RowanStrategy", "ReversalAwaiting",
                                "Awaiting flatness: positions/orders still present");
                        }
                    }

                    if (_reversalPending.FlatConfirmed)
                    {
                        if (_reversalPending.TickDelayRemaining > 0)
                            _reversalPending.TickDelayRemaining--;

                        bool timeElapsed = DateTime.UtcNow >= _reversalPending.EarliestEntryTime;
                        if (timeElapsed && _reversalPending.TickDelayRemaining > 0)
                            _reversalPending.TickDelayRemaining = 0;

                        bool ticksElapsed = _reversalPending.TickDelayRemaining <= 0;

                        if (ticksElapsed && timeElapsed)
                        {
                            pendingToExecute = _reversalPending;
                            //_reversalPending = null; //Fix for reversal trades
                        }
                    }
                }
            }

            if (pendingToExecute != null)
            {
                pendingToExecute.Stage = ReversalStage.Entering;
                LogReversalStage(pendingToExecute.Stage, "Pending reversal ready to enter");
                var md = pendingToExecute.MarketData;
                md.Symbol ??= this.Symbol;
                md.currentPrice = currentBarPrice;
                md.PreviousLow = previousLow;
                md.PreviousHigh = previousHigh;
                md.AtrInTicks = atrInTicks;
                md.SlTriggerPrice = pendingToExecute.TargetSide == Side.Buy ? previousLow : previousHigh;
                pendingToExecute.MarketData = md;

                if (ExecuteDelayedReversalEntry(pendingToExecute))
                    return;
            }

            // Tick-level reversal detection (before trailing or bar-close logic)
            if (this._strategyActive && this.AllowToTrade && !double.IsNaN(currentBarPrice))
            {
                bool canAttemptReversal;
                lock (_reversalLock)
                {
                    canAttemptReversal = _reversalPending == null;
                }

                if (canAttemptReversal)
                {
                    var tickEntrySignal = this.CalculateTradeSignal(true, allowLogging: false);
                    var tickExitSignal = this.CalculateTradeSignal(false, allowLogging: false);
                    var tickAction = DetermineTradeAction(tickEntrySignal, tickExitSignal);

                    if (this.ExposeSide == InternalExpositionSide.Both)
                    {
                        AppLog.Error("RowanStrategy", "ExposureCheck", "Detected exposure on both sides during tick evaluation - forcing flat state");
                        this.ForceClosePositions(5);
                    }
                    else if (tickAction == TradeAction.Revert)
                    {
                        var tickMarketData = new SlTpData
                        {
                            Symbol = this.Symbol,
                            currentPrice = currentBarPrice,
                            AtrInTicks = atrInTicks,
                            PreviousLow = previousLow,
                            PreviousHigh = previousHigh
                        };

                        if (ExecuteReversal(tickMarketData, tickEntrySignal, tickExitSignal, true))
                            return;
                    }
                }
            }

            if (!isBarClose && this.Strategy is RowanSlTpStrategy tickTrailStrategy && tickTrailStrategy.SlModeType == SlMode.AtrTrailing)
            {
                try
                {
                    this.UpdateSlTp(new SlTpData
                    {
                        Symbol = this.Symbol,
                        currentPrice = currentBarPrice,
                        AtrInTicks = atrInTicks,
                        PreviousLow = previousLow,
                        PreviousHigh = previousHigh
                    }, isSl: true);
                }
                catch (Exception ex)
                {
                    AppLog.Error("RowanStrategy", "TickTrailing", $"Failed to update trailing SL on tick: {ex.Message}");
                }
            }

            // PHASE 4: TRAILING
            // Mode 0 (PreviousCandle): Trail at bar close only
            // Mode 2 (AtrTrailing): Trail every tick
            if (this.Strategy is RowanSlTpStrategy trailStrategy && this._manager is TpSlPositionManager trailManager)
            {
                bool shouldTrailNow = false;
                
                if (trailStrategy.SlModeType == SlMode.AtrTrailing)
                {
                    // Mode 2: Trail on every update (tick)
                    AppLog.System("RowanStrategy", "AtrTrailingTick", $"ATR trailing update triggered at price={currentBarPrice:F2}");
                    shouldTrailNow = true;
                }
                else if (trailStrategy.SlModeType == SlMode.PreviousCandle && isBarClose)
                {
                    // Mode 0: Trail only at bar close
                    shouldTrailNow = true;
                }
                
                if (shouldTrailNow && !double.IsNaN(currentBarPrice))
                {
                    var activeItems = trailManager.Items
                        .OfType<TpSlItemPosition>()
                        .Where(it => it.Position != null && 
                                    it.Status != PositionManagerStatus.Closed && 
                                    it.Status != PositionManagerStatus.Aborted)
                        .ToList();

                    if (activeItems.Count > 0)
                    {
                        var trailingData = new SlTpData
                        {
                            Symbol = this.Symbol,
                            currentPrice = currentBarPrice,
                            AtrInTicks = atrInTicks,
                            PreviousLow = previousLow,
                            PreviousHigh = previousHigh
                        };

                        foreach (var activeItem in activeItems)
                        {
                            try
                            {
                                var updateDelegate = trailStrategy.UpdateSl(trailingData, activeItem);
                                if (updateDelegate != null)
                                {
                                    // PREVIEW: where SL is supposed to be vs where it actually is
                                    double currentSl = double.NaN;
                                    try
                                    {
                                        currentSl = activeItem.GetStopLossOrder(this.Symbol)?.TriggerPrice ?? activeItem.ExpectedSlPrice;
                                    }
                                    catch { currentSl = activeItem.ExpectedSlPrice; }

                                    double proposedSl = double.NaN;
                                    try { proposedSl = updateDelegate(currentSl); } catch { /* ignore preview errors */ }

                                    if (!double.IsNaN(currentSl) && !double.IsNaN(proposedSl))
                                    {
                                        AppLog.Trading("RowanStrategy", "SlPreview",
                                            $"[Item {activeItem.Id}] SL preview → current={currentSl:F2}, proposed={proposedSl:F2}, price={trailingData.currentPrice:F2}");
                                    }

                                    trailManager.UpdateSl(activeItem, updateDelegate);
                                }
                            }
                            catch (Exception ex)
                            {
                                AppLog.Error("RowanStrategy", "TrailingSL", 
                                    $"Failed to update SL for bundleItem {activeItem.Id}: {ex.Message}");
                            }
                        }
                    }
                }
            }

            // PHASE 4: CRITICAL - Stale limit cancellation on bar close (1 bar timeout)
            if (_pendingEntry != null && isBarClose)
            {
                int currentBarIndex = this.HistoryProvider?.HistoricalData?.Count ?? 0;
                
                // Check if limit order is stale (placed on previous bar)
                if (!string.IsNullOrEmpty(_pendingEntry.LimitOrderId) && 
                    currentBarIndex > _pendingEntry.PlacementBarIndex)
                {
                    var limitOrder = Core.Instance.Orders.FirstOrDefault(o => o.Id == _pendingEntry.LimitOrderId);
                    
                    if (limitOrder != null && 
                        (limitOrder.Status == OrderStatus.Opened || limitOrder.Status == OrderStatus.PartiallyFilled))
                    {
                        AppLog.Trading("RowanStrategy", "StaleLimitCancel",
                            $"Cancelling unfilled limit {limitOrder.Id} at {limitOrder.Price:F2} (placed bar {_pendingEntry.PlacementBarIndex}, now {currentBarIndex})");
                        ClearPendingEntry("Limit timeout - bar closed without fill");
                    }
                    else if (limitOrder == null || limitOrder.Status == OrderStatus.Filled)
                    {
                        // Order filled or already gone - just clear pending
                        AppLog.System("RowanStrategy", "LimitFilled",
                            $"Limit order {_pendingEntry.LimitOrderId} filled or removed, clearing pending");
                        _pendingEntry = null;
                    }
                }
            }

            // Handle pending entries for offset entry (market order mode)
            // Check on every update (ticks) when in market order mode
            if (this._useOffsetEntry != 0 && this._useOffsetLimitOrders == 0 && _pendingEntry != null)
            {
                double currentPrice = item[PriceType.Last];
                bool shouldExecute = false;
                
                if (_pendingEntry.Side == Side.Buy)
                {
                    // Long: execute when price drops to or below target
                    shouldExecute = currentPrice <= _pendingEntry.TargetPrice;
                }
                else
                {
                    // Short: execute when price rises to or above target
                    shouldExecute = currentPrice >= _pendingEntry.TargetPrice;
                }
                
                if (shouldExecute)
                {
                    AppLog.Trading("RowanStrategy", "OffsetEntry", 
                        $"Executing pending {_pendingEntry.Side} entry at {currentPrice}, Target was {_pendingEntry.TargetPrice}");
                    
                    // PHASE 2: Risk gate before offset-market execute
                    if (!PreTradeRiskCheck("OffsetMarketExecute", _pendingEntry.IsReversal))
                    {
                        AppLog.Trading("RowanStrategy", "OffsetEntry", "Offset market execute blocked by risk gate");
                        _pendingEntry = null;
                        return;
                    }
                    
                    this.ComputeTradeAction(_pendingEntry.MarketData, _pendingEntry.Side, _pendingEntry.IsReversal);
                    _pendingEntry = null;
                }
            }

            if (!isBarClose)
                return;

            if (this._loadAsync && !this.HistoryProvider.VolumeDataReady) 
                return;
            try
            {
                if (!this.AllowToTrade)
                {
                    double realizedLoss;
                    double floatingLoss;
                    double totalLoss = GetSessionLoss(out realizedLoss, out floatingLoss);
                    bool maxLossReached = totalLoss < 0 && Math.Abs(totalLoss) >= Math.Abs(_maxSessionLos);
                    bool sessionActive = StaticSessionManager.CurrentStatus == Status.Active;

                    bool reversalInProgress;
                    lock (_reversalLock)
                    {
                        reversalInProgress = _reversalPending != null;
                    }

                    if (reversalInProgress && !sessionActive && !maxLossReached)
                    {
                        AppLog.System("RowanStrategy", "SessionGuard",
                            "Session inactive but reversal pending - applying grace window");
                    }
                    else
                    {
                        // Clear pending entry when trading not allowed
                        ClearPendingEntry("Trading not allowed - session inactive or max loss reached");

                        if (sessionActive && maxLossReached && !_sessionClosed)
                        {
                            double realizedDraw = realizedLoss < 0 ? -realizedLoss : 0;
                            double floatingDraw = floatingLoss < 0 ? -floatingLoss : 0;
                            double totalDraw = totalLoss < 0 ? -totalLoss : 0;

                            AppLog.Trading("RowanStrategy", "SessionGuard",
                                $"Max session loss reached (realized={realizedDraw:F2}, floating={floatingDraw:F2}, total={totalDraw:F2})");
                            this.ForceClosePositions(5);
                            _sessionClosed = true;
                        }

                        return;
                    }
                }
                
                // CRITICAL: Reversal timeout failsafe
                // If reversal takes > 30 seconds, abort and clear state
                lock (_reversalLock)
                {
                if (_reversalPending != null)
                {
                    var elapsed = (DateTime.UtcNow - _reversalPending.InitiatedTime).TotalSeconds;
                    
                    if (elapsed > 30)
                    {
                        AppLog.Error("RowanStrategy", "ReversalTimeout", 
                                $"Reversal timed out after {elapsed:F1}s with {_reversalPending.ClosingItemIds.Count} positions still open - aborting");
                        
                        LogReversalStage(ReversalStage.None, $"Reversal timeout at {elapsed:F1}s");
                        _reversalBypassArmed = false;
                        _reversalPending = null;
                        
                        // Refresh exposure to get accurate state
                        RefreshExposureTracking();
                        }
                    }
                }
            //TODO: [DEBUG] Validate ATR-based slippage computation for entry price

            //TODO: [DEBUG] Double-check history index offsets when reading price levels
            double effectivePrice = currentBarPrice;
            if (double.IsNaN(effectivePrice))
            {
                try { effectivePrice = item[PriceType.Open]; }
                catch
                {
                    try { effectivePrice = item[PriceType.Close]; }
            catch
            {
                        try { effectivePrice = item[PriceType.Last]; }
                        catch { effectivePrice = 0.0; }
                    }
                }
            }

            var marketData = new SlTpData
            {
                    Symbol = this.Symbol,
                currentPrice = effectivePrice,
                AtrInTicks = atrInTicks,
                PreviousLow = previousLow,
                PreviousHigh = previousHigh,
                };
                TradeSignal entry_signal = this.CalculateTradeSignal(true);
                TradeSignal exit_signal = this.CalculateTradeSignal(false);
                TradeAction action = DetermineTradeAction(entry_signal, exit_signal);

                if (this.ExposeSide == InternalExpositionSide.Both)
                {
                        AppLog.Error("RowanStrategy", "ExposureCheck", "Exposed on Both Sides positions");
                        this.ForceClosePositions(5);
                    action = TradeAction.Wait;  
                }

                if (this._lotQuantity > 0)
                    this.OverrideQuantity(this.SetQuantity());

                if (!_strategyActive)
                    return;

                //TODO: [DEBUG] Confirm entry sizing respects max exposure thresholds

                // PHASE 1: EXIT-FIRST PRIORITY - Handle exits before any entries
                // Close signal: market-close all positions, clear SL/TP, return
                if (action == TradeAction.Close)
                {
                    ClearPendingEntry("Close signal");
                    bool res = this.ForceClosePositions(5);
                    
                    if (res)
                    {
                        AppLog.Trading("RowanStrategy", "TradeSignal", $"ALL POSITIONS CLOSED EntrySignal={entry_signal}, ExitSignal={exit_signal}, Action={action}");
                        foreach (var logsitem in this._logsEntry)
                            AppLog.Trading("RowanStrategy", "EntryDetails", $"Entry Details: {logsitem}");
                        foreach (var logsExitem in this._logsExits)
                            AppLog.Trading("RowanStrategy", "ExitDetails", $"Exit Details: {logsExitem}");
                    }
                    else
                    {
                        AppLog.Error("RowanStrategy", "TradeSignal", $"FAILED TO CLOSE POSITIONS, STRATEGY STOPPED EntrySignal={entry_signal}, ExitSignal={exit_signal}, Action={action}");
                        foreach (var logsitem in this._logsEntry)
                            AppLog.Trading("RowanStrategy", "EntryDetails", $"Entry Details: {logsitem}");
                        foreach (var logsExitem in this._logsExits)
                            AppLog.Trading("RowanStrategy", "ExitDetails", $"Exit Details: {logsExitem}");
                        this._strategyActive = false;
                    }
                    return;  // Exit-first: no further processing
                }

                // Revert signal: flatten first (existing pipeline handles exit-before-entry), then return
                if (action == TradeAction.Revert)
                {
                    if (ExecuteReversal(marketData, entry_signal, exit_signal, false))
                        return;
                }

                // PHASE 2: ENTRY HANDLING - Only reached if not exiting
                if (action == TradeAction.Buy || action == TradeAction.Sell)
                {
                    if (ExposedCount >= this._maxOpen)
                    {
                        AppLog.Trading("RowanStrategy", "TradeSignal", $"AVOIDED DUE MAX EXPO REACHED");
                        AppLog.Trading("RowanStrategy", "TradeSignalContext", $"EntrySignal={entry_signal}, ExitSignal={exit_signal}, Action={action}");
                        foreach (var logsitem in this._logsEntry)
                            AppLog.Trading("RowanStrategy", "EntryDetails", $"Entry Details: {logsitem}");
                        foreach (var logsExitem in this._logsExits)
                            AppLog.Trading("RowanStrategy", "ExitDetails", $"Exit Details: {logsExitem}");
                    }
                    else
                    {
                        Side entrySide = action == TradeAction.Buy ? Side.Buy : Side.Sell;
                        
                        // Exposure will be refreshed by RefreshExposureTracking() at next Update()
                        
                        // Set SL trigger price
                        marketData.SlTriggerPrice = entrySide == Side.Buy 
                            ? this.HistoryProvider.HistoricalData[1][PriceType.Low]
                            : this.HistoryProvider.HistoricalData[1][PriceType.High];
                        
                        // PHASE 2: Risk gate before entry
                        if (!PreTradeRiskCheck("ImmediateEntry"))
                        {
                            AppLog.Trading("RowanStrategy", "TradeSignal", $"Entry blocked by risk gate");
                            return;
                        }
                        
                        // Check if offset entry is enabled
                        if (this._useOffsetEntry != 0)
                        {
                            // Clear any existing pending entry
                            ClearPendingEntry("New signal");
                            
                            double targetPrice = CalculateOffsetEntryPrice(entrySide, marketData.currentPrice);
                            
                            // Store pending entry
                            _pendingEntry = new PendingEntry
                            {
                                Side = entrySide,
                                TargetPrice = targetPrice,
                                OpenPrice = marketData.currentPrice,
                                MarketData = marketData,
                                SignalTime = DateTime.UtcNow,
                                IsReversal = false
                            };
                            
                            AppLog.Trading("RowanStrategy", "TradeSignal", 
                                $"Offset entry scheduled: {entry_signal}, Target={targetPrice}");
                            
                            // If limit mode, place limit order immediately
                            if (this._useOffsetLimitOrders != 0)
                            {
                                PlaceLimitOffsetEntry(entrySide, targetPrice, marketData);
                            }
                            else
                            {
                                AppLog.Trading("RowanStrategy", "TradeSignal", 
                                    "Market mode: waiting for price to reach target");
                            }
                        }
                        else
                        {
                            // Original immediate entry logic
                            this.ComputeTradeAction(marketData, entrySide);
                        }
                        
                        // Existing logging
                        AppLog.Trading("RowanStrategy", "TradeSignal", $"EntrySignal={entry_signal}, ExitSignal={exit_signal}, Action={action}");
                        foreach (var logsitem in this._logsEntry)
                            AppLog.Trading("RowanStrategy", "EntryDetails", $"Entry Details: {logsitem}");
                        foreach (var logsExitem in this._logsExits)
                            AppLog.Trading("RowanStrategy", "ExitDetails", $"Exit Details: {logsExitem}");
                    }
                }

                // PHASE 3: SL TRAILING - Only if not exiting/entering
                // (Close/Revert already returned above; Buy/Sell handled in previous block)
                else
                {
                    try
                    {
                        //TODO: [DEBUG] Track SL/TP adjustments for consistency with live positions

                        //🧠 HINT: [Non agiamo su segnali differenti]

                        this.UpdateSlTp(marketData, isSl: true);

                    }
                    catch { AppLog.Error("RowanStrategy", "UpdateSl", "Failed to update Sl"); }
                }

                if (this._verbosityFreqCount <= this._verbosityFreq)
                {
                    this._verbosityFreqCount++;

                    if (this._verbosityFreqCount == this._verbosityFreq)
                    {
                        AppLog.System("RowanStrategy", "VerboseStatus", $"Strategy status: SessionActive={StaticSessionManager.CurrentStatus}, AllowToTrade={this.AllowToTrade}");
                        AppLog.System("RowanStrategy", "VerboseExposure", $"ExposedSide={this.Metrics.ExposedSide}, ExposedCount={this.Metrics.ExposedCount}");
                        AppLog.System("RowanStrategy", "VerboseSignals", $"EntrySignal={entry_signal}, ExitSignal={exit_signal}, Action={action}");
                        foreach (var logsitem in this._logsEntry)
                            AppLog.System("RowanStrategy", "VerboseEntryDetails", $"Entry Details: {logsitem}");
                        foreach (var logsExitem in this._logsExits)
                            AppLog.System("RowanStrategy", "VerboseExitDetails", $"Exit Details: {logsExitem}");
                        this._verbosityFreqCount = 0;
                    }
                }

            }
            catch (Exception ex)
            {

                //TODO: [DEBUG] Escalate unexpected update exceptions with enriched diagnostics
                AppLog.Error("RowanStrategy", "Update", $"Rowan Strategy error at Update with message : {ex.Message}");
                throw;
            }
        } 

        public override void Update(object obj)
        {
            this.ProcessHistoryUpdate(obj as HistoryEventArgs, HistoryUpdAteType.NewItem);
        }

        protected override void OnHistoryUpdate(HistoryEventArgs e, HistoryUpdAteType updateType)
        {
            this.ProcessHistoryUpdate(e, updateType);
        }

        private void LogReversalStage(ReversalStage stage, string context)
        {
            string msg = $"Stage={stage}, Context={context}";
            if (_lastLoggedReversalStage != stage)
            {
                AppLog.Trading("RowanStrategy", "ReversalStage", msg);
                _lastLoggedReversalStage = stage;
            }
            else
            {
                AppLog.System("RowanStrategy", "ReversalStageTrace", msg);
            }
        }

        private bool ShouldTrailPreviousCandleIntrabar(TpSlItemPosition item, double currentPrice, double currentSl, RowanSlTpStrategy slStrategy)
        {
            if (slStrategy == null || this.Symbol == null || double.IsNaN(currentPrice) || double.IsNaN(currentSl))
                return false;

            bool priceAhead = item.Side == Side.Buy
                ? currentPrice > currentSl
                : currentPrice < currentSl;

            if (!priceAhead)
                return false;

            int thresholdTicks = Math.Max(1, slStrategy.min_slInTicks / 2);
            double ticksFromStop = Math.Abs(this.Symbol.CalculateTicks(currentSl, currentPrice));

            return ticksFromStop >= thresholdTicks;
        }

        private void ComputeTradeAction(SlTpData data, Side side, bool isReversal = false)
        {
            // CRITICAL FIX (RC2.2): Set reversal flag before Trade() call
            _currentTradeIsReversal = isReversal;
            try
            {
                this.Trade(side, data.currentPrice, data, data);
            }
            finally
            {
                // Always reset flag after trade attempt
                _currentTradeIsReversal = false;
            }
        }

        //TODO: [DEBUG] Validate forced close routine ensures manager state consistency
        private bool ForceClosePositions(int max_attempt)
        {
            try
            {
                // Cancel all unfilled orders first (including OCO children)
                CancelAllUnfilledOrders("Force close");

                var manager = this._manager as TpSlPositionManager;
                var activeItems = manager?.Items
                    .OfType<TpSlItemPosition>()
                    .Where(item => item.Status != PositionManagerStatus.Closed)
                    .ToList() ?? new List<TpSlItemPosition>();

                AppLog.Trading("RowanStrategy", "ForceClose", $"Closing {activeItems.Count} tracked item(s)");

                foreach (var item in activeItems)
                {
                    try
                    {
                        item.Quit();
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("RowanStrategy", "ForceClose", $"Quit failed for item {item.Id}: {ex.Message}");
                    }
                }

                // Fallback: directly close any remaining broker positions matching our instrument
                var brokerPositions = Core.Instance.Positions
                    .Where(p => AccountMatches(p.Account) && SymbolsMatch(p.Symbol))
                    .ToList();

                foreach (var pos in brokerPositions)
                {
                    try
                    {
                        pos.Close();
                        AppLog.System("RowanStrategy", "ForceClose", $"Sent close request for broker position {pos.Id}");
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("RowanStrategy", "ForceClose", $"Broker close failed for {pos.Id}: {ex.Message}");
                    }
                }
 
                // PHASE 5: Poll until all three conditions met: positions closed, orders cancelled, manager flat
                for (int i = 0; i < Math.Max(1, max_attempt); i++)
                {
                    // Give broker time to process
                    if (i > 0)
                        System.Threading.Thread.Sleep(500);
                    
                    // Check 1: Broker positions
                    bool brokerFlat = !Core.Instance.Positions
                        .Any(p => AccountMatches(p.Account) && SymbolsMatch(p.Symbol));
                    
                    // Check 2: Manager items
                    bool managerFlat = manager == null || !manager.Items
                        .OfType<TpSlItemPosition>()
                        .Any(item => item.Status != PositionManagerStatus.Closed);
                    
                    // Check 3: Outstanding orders (including orphaned SL/TP)
                    bool ordersCleared = !Core.Instance.Orders
                        .Any(o => SymbolsMatch(o.Symbol) && AccountMatches(o.Account) &&
                                 (o.Status == OrderStatus.Opened || o.Status == OrderStatus.PartiallyFilled));
                    
                    if (brokerFlat && managerFlat && ordersCleared)
                    {
                        manager?.PruneOrphanedItems();
                        EnsureExposureConsistency(true);
                        AppLog.Trading("RowanStrategy", "ForceClose", 
                            $"✅ Confirmed flat after {i+1} attempt(s): Broker={brokerFlat}, Manager={managerFlat}, Orders={ordersCleared}");
                        _slMissingAlerted.Clear();
                        return true;
                    }

                    AppLog.System("RowanStrategy", "ForceClose", 
                        $"Poll {i+1}/{max_attempt}: Broker={!brokerFlat}, Manager={!managerFlat}, Orders={!ordersCleared}, waiting 500ms");
                }
 
                AppLog.Error("RowanStrategy", "ForceClose", 
                    $"Failed to achieve flatness after {max_attempt} attempts");
                return false;
            }
            catch (Exception ex)
            {
                AppLog.Error("RowanStrategy", "ForceClose", $"Unexpected error during force close: {ex.Message}");
                return false;
            }
        }

        private TradeSignal CalculateTradeSignal(bool entrySign, bool allowLogging = true)
        {
            //TODO: [DEBUG] Validate signal tallies align with configured thresholds
            List<string> activeNames = entrySign ? _entryLineNames : _exitLineNames;

            int longCount = 0, shortCount = 0;

            void Tally(double v, ref int pos, ref int neg)
            {
                if (v > 0) pos++;
                else if (v < 0) neg++;
            }
            foreach (var name in activeNames)
            { 
                var v = GetLineValueByNameAny(name, entrySign, allowLogging);
                Tally(v, ref longCount, ref shortCount);
            }

            // Emit tally summary for diagnostics
            AppLog.System("RowanStrategy", entrySign ? "EntryTally" : "ExitTally",
                $"long={longCount}, short={shortCount}, min={(entrySign ? _entryMinConditions : _exitMinConditions)}");

            switch (entrySign)
            {
                case true:
                    if (longCount > shortCount)
                        if (longCount >= _entryMinConditions)
                            return TradeSignal.OpenBuy;
                        else
                            return TradeSignal.Wait;
                    else if (longCount < shortCount)
                        if (shortCount >= _entryMinConditions)
                            return TradeSignal.OpenSell;
                        else
                            return TradeSignal.Wait;
                    else
                            return TradeSignal.Wait;

                case false:
                    if (longCount > shortCount)
                        if (longCount >= _exitMinConditions)
                            return TradeSignal.CloseSell;
                        else
                            return TradeSignal.Wait;
                    else if (longCount < shortCount)
                        if (shortCount >= _exitMinConditions)
                            return TradeSignal.CloseLong;
                        else
                            return TradeSignal.Wait;
                    else
                        return TradeSignal.Wait;
            }
        }

        private TradeAction DetermineTradeAction(TradeSignal entrySignal, TradeSignal exitSignal)
        {
            // CRITICAL FIX (RA5.3): Exit signals ALWAYS take priority over entry signals
            // This prevents opening new positions when exit conditions are active
            
            // Check for conflicting signals and log them
            bool hasConflict = false;
            string conflictDetails = "";
            
            switch (this.ExposeSide)
            {
                case InternalExpositionSide.Long:
                    // Exit signal takes priority
                    if (exitSignal == TradeSignal.CloseLong)
                    {
                        if (entrySignal != TradeSignal.Wait)
                        {
                            hasConflict = true;
                            conflictDetails = $"Long position: Exit signal (CloseLong) overrides Entry signal ({entrySignal})";
                        }
                        return TradeAction.Close;
                    }
                    
                    // Reversal (opposite entry)
                    if (entrySignal == TradeSignal.OpenSell)
                        return TradeAction.Revert;
                    
                    // Add to position
                    if (entrySignal == TradeSignal.OpenBuy)
                        return TradeAction.Buy;
                    
                    return TradeAction.Wait;

                case InternalExpositionSide.Short:
                    // Exit signal takes priority
                    if (exitSignal == TradeSignal.CloseSell)
                    {
                        if (entrySignal != TradeSignal.Wait)
                        {
                            hasConflict = true;
                            conflictDetails = $"Short position: Exit signal (CloseSell) overrides Entry signal ({entrySignal})";
                        }
                        return TradeAction.Close;
                    }
                    
                    // Reversal (opposite entry) 
                    if (entrySignal == TradeSignal.OpenBuy)
                        return TradeAction.Revert;
                    
                    // Add to position
                    if (entrySignal == TradeSignal.OpenSell)
                        return TradeAction.Sell;
                    
                    return TradeAction.Wait;

                case InternalExpositionSide.Unexposed:
                    // When unexposed, allow entry signals even if exit signals are present
                    if (entrySignal == TradeSignal.OpenBuy)
                        return TradeAction.Buy;
                    if (entrySignal == TradeSignal.OpenSell)
                        return TradeAction.Sell;
                    // No entry signal, stay flat
                    return TradeAction.Wait;

                case InternalExpositionSide.Both:
                    return TradeAction.Close;

                default:
                    return TradeAction.Wait;
            }
            
            // Log conflict resolution if detected (unreachable due to early returns, but kept for future)
            if (hasConflict)
            {
                AppLog.System("RowanStrategy", "SignalConflict",
                    $"⚠️ CONFLICT RESOLVED: {conflictDetails}");
            }
        }

        // Helper: centralized conflict logging for entry/exit signals
        private void LogSignalConflict(TradeSignal entrySignal, TradeSignal exitSignal, InternalExpositionSide side)
        {
            try
            {
                if (entrySignal == TradeSignal.Wait && exitSignal == TradeSignal.Wait)
                    return;

                string sideDesc = side.ToString();
                string entryDesc = entrySignal.ToString();
                string exitDesc = exitSignal.ToString();

                // Compose a concise diagnostic message
                string msg = $"Signal Conflict detected on side={sideDesc}: entry={entryDesc}, exit={exitDesc}";
                AppLog.System("RowanStrategy", "SignalConflict", msg);

                // If both signals exist, prefer exit => give more detail
                if (entrySignal != TradeSignal.Wait && exitSignal != TradeSignal.Wait)
                {
                    AppLog.System("RowanStrategy", "SignalConflict",
                        $"⚠️ Exit precedence enforced: exit={exitDesc} overrides entry={entryDesc}");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("RowanStrategy", "SignalConflict", $"Failed to log signal conflict: {ex.Message}");
            }
        }

        private bool ExecuteReversal(SlTpData marketData, TradeSignal entrySignal, TradeSignal exitSignal, bool triggeredOnTick)
        {
            string triggerSource = triggeredOnTick ? "Tick" : "BarClose";
            _slMissingAlerted.Clear();

            ClearPendingEntry($"{triggerSource} reversal signal");
            CancelAllUnfilledOrders($"{triggerSource} reversal cleanup");

            var manager = this._manager as TpSlPositionManager;
            var managedItems = manager?.Items.OfType<TpSlItemPosition>().ToList() ?? new List<TpSlItemPosition>();
            foreach (var item in managedItems)
                item.ResetProtectiveOrders();

            try
            {
                var history = this.HistoryProvider?.HistoricalData;
                if (history != null && history.Count > 1)
                {
                    double rawPivot = entrySignal == TradeSignal.OpenBuy
                        ? history[1][PriceType.Low]
                        : history[1][PriceType.High];
                    marketData.SlTriggerPrice = rawPivot;
                }
            }
            catch
            {
                marketData.SlTriggerPrice = double.NaN;
            }

            if (double.IsNaN(marketData.SlTriggerPrice) || marketData.SlTriggerPrice <= 0)
            {
                double cachedPivot = entrySignal == TradeSignal.OpenBuy ? _cachedPreviousLow : _cachedPreviousHigh;
                marketData.SlTriggerPrice = cachedPivot;
                if (!double.IsNaN(cachedPivot))
                {
                    AppLog.System("RowanStrategy", "ReversalPivotFallback",
                        $"Using cached pivot {cachedPivot:F2} for immediate reversal ({entrySignal})");
                }
            }

            var activeItems = managedItems
                .Where(it => it.Status != PositionManagerStatus.Closed)
                .ToList();

            var brokerPositions = Core.Instance.Positions
                .Where(p => AccountMatches(p.Account) && SymbolsMatch(p.Symbol))
                .GroupBy(p => p.Id)
                .Select(g => g.First())
                .ToList();

            Side targetSide = entrySignal == TradeSignal.OpenBuy ? Side.Buy : Side.Sell;

            bool PerformImmediateEntry(string reason)
            {
                AppLog.Trading("RowanStrategy", "Reversal",
                    $"[{triggerSource}] {reason} - entering {targetSide} immediately");

                CancelAllUnfilledOrders($"{triggerSource} reversal immediate cleanup");

                if (!PreTradeRiskCheck("ImmediateEntry", true))
                {
                    AppLog.Error("RowanStrategy", "Reversal",
                        $"[{triggerSource}] Risk gate blocked immediate reversal entry");
                    return true;
                }

                foreach (var logsitem in this._logsEntry)
                    AppLog.Trading("RowanStrategy", "EntryDetails", $"Entry Details: {logsitem}");
                foreach (var logsExitem in this._logsExits)
                    AppLog.Trading("RowanStrategy", "ExitDetails", $"Exit Details: {logsExitem}");

                if (this._useOffsetEntry != 0)
                {
                    double targetPrice = CalculateOffsetEntryPrice(targetSide, marketData.currentPrice);

                    _pendingEntry = new PendingEntry
                    {
                        Side = targetSide,
                        TargetPrice = targetPrice,
                        OpenPrice = marketData.currentPrice,
                        MarketData = marketData,
                        SignalTime = DateTime.UtcNow,
                        IsReversal = true
                    };

                    AppLog.Trading("RowanStrategy", "TradeSignal",
                        $"Offset entry scheduled ({triggerSource} reversal): {entrySignal}, Target={targetPrice}");

                    if (this._useOffsetLimitOrders != 0)
                    {
                        PlaceLimitOffsetEntry(targetSide, targetPrice, marketData, true);
                    }
                    else
                    {
                        AppLog.Trading("RowanStrategy", "TradeSignal",
                            $"Market mode ({triggerSource} reversal): waiting for price to reach target");
                    }
                }
                else
                {
                    this.ComputeTradeAction(marketData, targetSide, isReversal: true);
                }

                return true;
            }

            AppLog.Trading("RowanStrategy", "Reversal",
                $"[{triggerSource}] EntrySignal={entrySignal}, ExitSignal={exitSignal}, TargetSide={targetSide}, ActiveItems={activeItems.Count}, BrokerPositions={brokerPositions.Count}, Exposure={this.ExposeSide}");

            if (activeItems.Count == 0 && brokerPositions.Count == 0)
                return PerformImmediateEntry("No positions to close");

            if (activeItems.Count == 0 && brokerPositions.Count > 0)
            {
                AppLog.System("RowanStrategy", "Reversal",
                    $"[{triggerSource}] No tracked items but {brokerPositions.Count} broker position(s) detected - forcing close before reversal entry");

                if (!this.ForceClosePositions(5))
                {
                    AppLog.Error("RowanStrategy", "Reversal",
                        $"{triggerSource} reversal unable to flatten broker positions - aborting");
                    return false;
                }

                RefreshExposureTracking();

                if (!VerifyCompletelyFlat(3))
                {
                    AppLog.Error("RowanStrategy", "Reversal",
                        $"{triggerSource} reversal still not flat after broker close - aborting");
                    return false;
                }

                AppLog.System("RowanStrategy", "Reversal",
                    $"[{triggerSource}] Broker positions cleared - proceeding with delayed reversal entry flow");

                // Re-query broker positions in case new ones appeared (should be zero)
                brokerPositions = Core.Instance.Positions
                    .Where(p => AccountMatches(p.Account) && SymbolsMatch(p.Symbol))
                    .GroupBy(p => p.Id)
                    .Select(g => g.First())
                    .ToList();

                if (brokerPositions.Count == 0 && this.ExposedCount == 0)
                    return PerformImmediateEntry("Broker positions flattened");
            }

            brokerPositions = brokerPositions
                .Where(p => p != null)
                .ToList();

            lock (_reversalLock)
            {
                var closingItemIds = activeItems.Select(item => item.Id).ToHashSet();
                var closingPositionIds = brokerPositions.Select(p => p.Id).ToHashSet();

                _reversalPending = new ReversalPending
                {
                    TargetSide = targetSide,
                    MarketData = marketData,
                    ClosingItemIds = closingItemIds,
                    ClosingPositionIds = closingPositionIds,
                    InitiatedTime = DateTime.UtcNow,
                    TickDelayRemaining = ReversalTickDelay,
                    EarliestEntryTime = DateTime.UtcNow + ReversalMinDelay,
                    FlatConfirmed = false,
                    Stage = ReversalStage.Pending
                };
                LogReversalStage(_reversalPending.Stage, $"ExecuteReversal: queued {activeItems.Count} items");
            }

            foreach (var posItem in activeItems)
            {
                AppLog.Trading("RowanStrategy", "ReversalDiag",
                    $"  Tracked item: Id={posItem.Id}, PositionId={posItem.PositionId}, Side={posItem.Side}");
            }

            foreach (var logsitem in this._logsEntry)
                AppLog.Trading("RowanStrategy", "EntryDetails", $"Entry Details: {logsitem}");
            foreach (var logsExitem in this._logsExits)
                AppLog.Trading("RowanStrategy", "ExitDetails", $"Exit Details: {logsExitem}");

            AppLog.Trading("RowanStrategy", "Reversal",
                $"Initiating flatten ({triggerSource}) for {activeItems.Count} tracked item(s) and {brokerPositions.Count} broker position(s) before entering {targetSide}");

            foreach (var pos in brokerPositions)
            {
                try
                {
                    pos.Close();  // Market close (fastest, asynchronous)
                    AppLog.Trading("RowanStrategy", "ReversalClose",
                        $"Market closed position {pos.Id}, Side={pos.Side}, Qty={pos.Quantity}");
                }
                catch (Exception ex)
                {
                    AppLog.Error("RowanStrategy", "ReversalClose",
                        $"Failed to close position {pos.Id}: {ex.Message}");
                }
            }

            // PHASE 3 FIX: Cancel ALL orders for this symbol/account (including orphaned SL/TP)
            var allOrders = Core.Instance.Orders
                .Where(o => SymbolsMatch(o.Symbol) && AccountMatches(o.Account) &&
                            (o.Status == OrderStatus.Opened || o.Status == OrderStatus.PartiallyFilled))
                .ToList();

            foreach (var ord in allOrders)
            {
                try  
                {
                    //Core.Instance.CancelOrder((IOrder)ord);
                    Core.Instance.CancelOrder(ord);
                    AppLog.Trading("RowanStrategy", "ReversalCancelOrder",
                        $"Cancelled order {ord.Id}, Type={ord.OrderType?.Name}, Price/Trigger={ord.Price}/{ord.TriggerPrice}");
                }
                catch (Exception ex)
                {
                    AppLog.System("RowanStrategy", "ReversalCancelOrder",
                        $"Cancel failed for order {ord.Id}: {ex.Message}");           
                }
            }

            // PHASE 3 FIX: Clear local items AFTER broker closes sent
            foreach (var item in activeItems)
            {
                item.SetPosition(null);  // Unbind from position
                item.StopLossOrderId = null;
                item.TakeProfitOrderId = null;
            }

            manager?.PruneOrphanedItems();

            lock (_reversalLock)
            {
                if (_reversalPending != null)
                {
                    _reversalPending.Stage = ReversalStage.Flattening;
                    LogReversalStage(_reversalPending.Stage, "ExecuteReversal: waiting for flatness");
                }
            }

            bool closeResult = this.ForceClosePositions(5);

            if (!closeResult)
            {
                AppLog.Error("RowanStrategy", "Reversal",
                    $"{triggerSource} reversal failed to close positions - aborting and disabling strategy");
                lock (_reversalLock)
                {
                    LogReversalStage(ReversalStage.None, $"ForceClose failure during reversal ({triggerS3ource})");
                    _reversalBypassArmed = false;
                    _reversalPending = null;
                }
                this._strategyActive = false;
            }

            return true;
        }

        private bool ExecuteDelayedReversalEntry(ReversalPending pending)
        {
            if (pending == null)
                return false;

            var side = pending.TargetSide;
            var data = pending.MarketData;
            data.Symbol ??= this.Symbol;

            if (double.IsNaN(data.currentPrice) || data.currentPrice == 0.0)
            {
                try
                {
                    data.currentPrice = this.HistoryProvider?.HistoricalData?[0][PriceType.Last] ?? 0.0;
                }
                catch
                {
                    data.currentPrice = 0.0;
                }
            }

            AppLog.Trading("RowanStrategy", "Reversal",
                $"Delay satisfied - entering {side} after reversal cleanup");

            // DIAGNOSTIC: before gating, report what is supposed to happen
            AppLog.Trading("RowanStrategy", "ReversalIntent",
                $"About to enter {side} after flatness: price={data.currentPrice:F2}, SLTrigger={data.SlTriggerPrice:F2}, Exposed={this.ExposedCount}/{this._maxOpen}");

            CancelAllUnfilledOrders("Reversal delayed pre-check");

            if (!PreTradeRiskCheck("ReversalDelayedEntry", true))
            {
                AppLog.Error("RowanStrategy", "Reversal",
                    "Risk check failed after reversal delay; aborting entry");
                return false;
            }

            if (double.IsNaN(data.SlTriggerPrice))
            {
                data.SlTriggerPrice = side == Side.Buy ? data.PreviousLow : data.PreviousHigh;
            }

            if (this._useOffsetEntry != 0)
            {
                ClearPendingEntry("Reversal delayed entry");

                double targetPrice = CalculateOffsetEntryPrice(side, data.currentPrice);

                _pendingEntry = new PendingEntry
                {
                    Side = side,
                    TargetPrice = targetPrice,
                    OpenPrice = data.currentPrice,
                    MarketData = data,
                    SignalTime = DateTime.UtcNow,
                    IsReversal = true
                };

                if (this._useOffsetLimitOrders != 0)
                {
                    AppLog.Trading("RowanStrategy", "Reversal",
                        $"Placing delayed reversal limit {side} at {targetPrice}");
                    PlaceLimitOffsetEntry(side, targetPrice, data, true);
                }
                else
                {
                    AppLog.Trading("RowanStrategy", "Reversal",
                        $"Delayed reversal market offset armed: waiting for price {targetPrice}");
                }
            }
            else
            {
                AppLog.Trading("RowanStrategy", "Reversal",
                    $"Placing immediate reversal market entry {side} at {data.currentPrice:F2}");
                this.ComputeTradeAction(data, side, isReversal: true);
            }

            pending.MarketData = data;
            pending.Stage = ReversalStage.Completed;
            LogReversalStage(pending.Stage, "ExecuteDelayedReversalEntry: entry triggered");
            return true;
        }
        private double CalculateOffsetEntryPrice(Side side, double openPrice)
        {
            // Get ATR value in price units
            double atrValue = this._offsetAtrIndicator?.GetValue(1) ?? 0.0;
            
            if (atrValue <= 0 || double.IsNaN(atrValue) || double.IsInfinity(atrValue))
            {
                AppLog.Error("RowanStrategy", "OffsetCalc", "Invalid ATR for offset calculation, using open price");
                return openPrice;
            }
            
            // Calculate offset in ticks
            double offsetInTicks = Math.Abs(this.Symbol.CalculateTicks(
                atrValue + openPrice, openPrice)) * this._offsetAtrMultiplier;
            
            // Apply offset (subtract for long, add for short)
            double targetPrice = side == Side.Buy
                ? this.Symbol.CalculatePrice(openPrice, -offsetInTicks)
                : this.Symbol.CalculatePrice(openPrice, offsetInTicks);
            
            AppLog.Trading("RowanStrategy", "OffsetCalc", 
                $"Calculated offset entry: Side={side}, Open={openPrice}, ATR={atrValue:F2}, " +
                $"Offset={offsetInTicks:F1} ticks, Target={targetPrice}");
            
            // Round to tick size before returning
            return this.Symbol.RoundPriceToTickSize(targetPrice);
        }

        // PHASE A/B: Preflight and OMS classify/retry for entry orders placed by this strategy (non-close orders)
        private void PreflightOrder(PlaceOrderRequestParameters req)
        {
            if (req == null || this.Symbol == null)
                return;

            // Tick rounding and field semantics
            var allowed = req.OrderTypeId;
            var orderType = this.Symbol.GetAlowedOrderTypes(OrderTypeUsage.Order)?.FirstOrDefault(o => o.Id == allowed);

            if (orderType != null)
            {
                if (orderType.Behavior == OrderTypeBehavior.Market)
                {
                    // Market: no price fields
                    req.Price = double.NaN;
                    req.TriggerPrice = double.NaN;
                }
                else if (orderType.Behavior == OrderTypeBehavior.Limit)
                {
                    // Limit: Price only
                    if (!double.IsNaN(req.Price)) req.Price = this.Symbol.RoundPriceToTickSize(req.Price);
                    req.TriggerPrice = double.NaN;
                }
                else if (orderType.Behavior == OrderTypeBehavior.Stop)
                {
                    // Stop: Trigger only
                    if (!double.IsNaN(req.TriggerPrice)) req.TriggerPrice = this.Symbol.RoundPriceToTickSize(req.TriggerPrice);
                    req.Price = double.NaN;
                }
            }
        }

        private TradingOperationResult PlaceOrderWithRetry(PlaceOrderRequestParameters req, string context)
        {
            try
            {
                PreflightOrder(req);
                var result = Core.Instance.PlaceOrder(req);
                if (result.Status == TradingOperationResultStatus.Success)
                    return result;

                string msg = result.Message ?? "unknown";
                AppLog.Error("RowanStrategy", "OmsRefuse", $"{context}: Refuse: {msg} req: beh? posId={req.PositionId ?? "-"} price={req.Price} trig={req.TriggerPrice}");

                // Single corrective retry paths
                bool retried = false;

                // Off-tick/increment → re-round then retry
                if (msg.IndexOf("tick", StringComparison.OrdinalIgnoreCase) >= 0 || msg.IndexOf("increment", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (!double.IsNaN(req.Price)) req.Price = this.Symbol.RoundPriceToTickSize(req.Price);
                    if (!double.IsNaN(req.TriggerPrice)) req.TriggerPrice = this.Symbol.RoundPriceToTickSize(req.TriggerPrice);
                    retried = true;
                }

                // Unsupported parameter → drop additional and retry
                if (!retried && (msg.IndexOf("not supported", StringComparison.OrdinalIgnoreCase) >= 0 || msg.IndexOf("reduce", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    if (req.AdditionalParameters != null)
                        req.AdditionalParameters.Clear();
                    retried = true;
                }

                if (retried)
                {
                    var r2 = Core.Instance.PlaceOrder(req);
                    if (r2.Status != TradingOperationResultStatus.Success)
                        AppLog.Error("RowanStrategy", "OmsRefuse", $"{context}: retry failed: {r2.Message}");
                    return r2;
                }

                return result;
            }
            catch (Exception ex)
            {
                AppLog.Error("RowanStrategy", "OmsRefuse", $"{context}: exception during place: {ex.Message}");
                throw;
            }
        }

        private void PlaceLimitOffsetEntry(Side side, double targetPrice, SlTpData marketData, bool isReversal = false)
        {
            // PRE-FLIGHT CHECK: Session active?
            if (StaticSessionManager.CurrentStatus != Status.Active)
            {
                AppLog.Trading("RowanStrategy", "OffsetEntry", "Order blocked: Not in trading session");
                return;
            }
            
            // PRE-FLIGHT CHECK: Risk limits
            if (!PreTradeRiskCheck("PlaceLimitOffsetEntry", isReversal))
                return;
            
            try
            {
                var comment = GenerateComment();
                this.RegistredGuid.Add(comment);
                
                // For futures (NQ/ES): use unified contract sizing
                double quantity = this.CalculateContractQuantity();
                
                var limitOrderType = Symbol.GetAlowedOrderTypes(OrderTypeUsage.Order)
                    .FirstOrDefault(x => x.Behavior == OrderTypeBehavior.Limit);
                
                if (limitOrderType == null)
                {
                    AppLog.Error("RowanStrategy", "OffsetEntry", "Limit orders not supported, falling back to market");
                    this.ComputeTradeAction(marketData, side, isReversal);
                    return;
                }
                
                // Round entry price to tick size (ES/NQ = 0.25)
                double roundedPrice = this.Symbol.RoundPriceToTickSize(targetPrice);
                
                // DIAGNOSTIC: Verify rounding actually happened
                AppLog.Error("RowanStrategy", "RoundingDiag",
                    $"BEFORE: {targetPrice}, AFTER: {roundedPrice}, TickSize: {this.Symbol.TickSize}");
                
                // PHASE 1: Limit order hygiene - set Price only (no TriggerPrice) per API docs
                var orderReq = new PlaceOrderRequestParameters
                {
                    Account = this.Account,
                    Symbol = this.Symbol,
                    Side = side,
                    Quantity = quantity,
                    Price = roundedPrice,  // Limit: price only
                    OrderTypeId = limitOrderType.Id,
                    Comment = $"{comment}.{OrderTypeSubcomment.Entry}"
                };
                
                var sl = Strategy.CalculateSl(marketData, side, roundedPrice);
                var tp = Strategy.CalculateTp(marketData, side, roundedPrice);

                double? plannedSl = null;
                if (sl != null && sl.Count > 0)
                    plannedSl = this.Symbol.RoundPriceToTickSize(sl[0]);

                double? plannedTp = null;
                if (tp != null && tp.Count > 0)
                    plannedTp = this.Symbol.RoundPriceToTickSize(tp[0]);

                this._manager?.PlanBracket(comment, plannedSl, plannedTp);
                
                // DIAGNOSTIC: Log exact order request before sending
                AppLog.Error("RowanStrategy", "OrderReqDiag",
                    $"Sending to broker: Price={orderReq.Price}, TriggerPrice={orderReq.TriggerPrice}, " +
                    $"Quantity={orderReq.Quantity}");
                
                var result = PlaceOrderWithRetry(orderReq, "OffsetLimitEntry");
                
                if (result.Status == TradingOperationResultStatus.Success)
                {
                    _pendingEntry.LimitOrderId = result.OrderId;
                    _pendingEntry.PlacementBarIndex = this.HistoryProvider?.HistoricalData?.Count ?? 0;  // PHASE 4: Track bar for timeout
                    
                    AppLog.Trading("RowanStrategy", "LimitPlaced", 
                        $"Limit {side} order {result.OrderId} placed at {roundedPrice}, bar={_pendingEntry.PlacementBarIndex}");
                }
                else
                {
                    AppLog.Error("RowanStrategy", "OffsetEntry", 
                        $"Failed to place limit order: {result.Message}");
                    _pendingEntry = null;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("RowanStrategy", "OffsetEntry", $"Error placing limit order: {ex.Message}");
                _pendingEntry = null;
            }
        }

        private void ClearPendingEntry(string reason)
        {
            if (_pendingEntry != null)
            {
                AppLog.Trading("RowanStrategy", "OffsetEntry", 
                    $"Clearing pending {_pendingEntry.Side} entry. Reason: {reason}");
                
                // Cancel limit order if one was placed
                if (!string.IsNullOrEmpty(_pendingEntry.LimitOrderId))
                {
                    var order = Core.Instance.Orders.FirstOrDefault(o => o.Id == _pendingEntry.LimitOrderId);
                    if (order != null && (order.Status == OrderStatus.Opened || order.Status == OrderStatus.PartiallyFilled))
                    {
                        // CRITICAL: Also cancel associated OCO bracket orders (SL/TP)
                        // These have the same GroupId but no position attached
                        string groupId = order.GroupId;
                        order.Cancel();
                        
                        if (!string.IsNullOrEmpty(groupId))
                        {
                            // PHASE 3: Handle composite GroupIds with token INTERSECTION (both sides)
                            // Split entry's GroupId into tokens
                            var entryTokens = groupId.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                                .Select(t => t.Trim())
                                .Where(t => !string.IsNullOrEmpty(t))
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);
                            
                            var ocoOrders = Core.Instance.Orders
                                .Where(o =>
                                {
                                    if (string.IsNullOrEmpty(o.GroupId)) return false;
                                    if (o.Id == order.Id) return false;
                                    if (o.Status != OrderStatus.Opened && o.Status != OrderStatus.PartiallyFilled) return false;
                                    
                                    // Parse composite GroupId and check for token intersection
                                    var orderTokens = o.GroupId.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                                        .Select(s => s.Trim())
                                        .Where(t => !string.IsNullOrEmpty(t));
                                    
                                    return orderTokens.Any(t => entryTokens.Contains(t));
                                })
                                .ToList();
                            
                            foreach (var ocoOrder in ocoOrders)
                            {
                                try
                                {
                                    ocoOrder.Cancel();
                                    AppLog.System("RowanStrategy", "OffsetEntry", 
                                        $"Cancelled OCO order: {ocoOrder.OrderType?.Behavior} @ {ocoOrder.TriggerPrice} (GroupId={ocoOrder.GroupId})");
                                }
                                catch (Exception ex)
                                {
                                    AppLog.Error("RowanStrategy", "OffsetEntry", 
                                        $"Failed to cancel OCO order {ocoOrder.Id}: {ex.Message}");
                                }
                            }
                        }
                    }
                }
                
                _pendingEntry = null;
            }
        }
        
        /// <summary>
        /// PHASE 3: Cancel only THIS STRATEGY's unfilled orders (scoped cancellation)
        /// Restricts to orders belonging to this strategy via Comment/GroupId/PositionId matching
        /// </summary>
        private void CancelAllUnfilledOrders(string reason)
        {
            // Get our tracked entry GroupId tokens for scoping
            var manager = this._manager as TpSlPositionManager;
            var ourEntryGroupIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ourPositionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            
            if (manager != null)
            {
                foreach (var item in manager.Items.OfType<TpSlItemPosition>())
                {
                    // Collect entry order GroupId tokens
                    if (!string.IsNullOrEmpty(item.EntryOrder?.GroupId))
                    {
                        foreach (var token in item.EntryOrder.GroupId.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var trimmed = token.Trim();
                            if (!string.IsNullOrEmpty(trimmed))
                                ourEntryGroupIds.Add(trimmed);
                        }
                    }
                    
                    // Collect position IDs
                    if (!string.IsNullOrEmpty(item.PositionId))
                        ourPositionIds.Add(item.PositionId);
                }
            }
            
            // Filter to only OUR orders
            var unfilledOrders = Core.Instance.Orders
                .Where(o => o.Symbol == this.Symbol && o.Account == this.Account &&
                           (o.Status == OrderStatus.Opened || o.Status == OrderStatus.PartiallyFilled))
                .Where(o =>
                {
                    // Match by Comment prefix (our GUID base)
                    if (!string.IsNullOrEmpty(o.Comment) && o.Comment.StartsWith(this.StrategyName + "_", StringComparison.OrdinalIgnoreCase))
                        return true;
                    
                    // Match by GroupId token intersection
                    if (!string.IsNullOrEmpty(o.GroupId) && ourEntryGroupIds.Count > 0)
                    {
                        var orderTokens = o.GroupId.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(t => t.Trim())
                            .Where(t => !string.IsNullOrEmpty(t));
                        
                        if (orderTokens.Any(t => ourEntryGroupIds.Contains(t)))
                            return true;
                    }
                    
                    // Match by PositionId
                    if (!string.IsNullOrEmpty(o.PositionId) && ourPositionIds.Contains(o.PositionId))
                        return true;
                    
                    return false;
                })
                .ToList();
            
            if (unfilledOrders.Any())
            {
                AppLog.Trading("RowanStrategy", "CancelAll", 
                    $"Cancelling {unfilledOrders.Count} unfilled order(s) (scoped to this strategy). Reason: {reason}");
                
                foreach (var order in unfilledOrders)
                {
                    try
                    {
                        order.Cancel();
                        AppLog.System("RowanStrategy", "CancelAll", 
                            $"Cancelled: {order.OrderType?.Behavior} {order.Side} @ {order.Price} (Id: {order.Id}, Comment: {order.Comment})");
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("RowanStrategy", "CancelAll", 
                            $"Failed to cancel order {order.Id}: {ex.Message}");
                    }
                }
            }
            else
            {
                AppLog.System("RowanStrategy", "CancelAll", $"No orders found to cancel (reason: {reason})");
            }
        }
    }
}


