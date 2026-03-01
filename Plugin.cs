#nullable enable

using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace NightManager
{
    [BepInPlugin("com.knarf.nightmanager", "NightManager", "1.0.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log = null!;

        private static ConfigEntry<bool> EnabledCfg = null!;
        private static ConfigEntry<bool> WaitForCustomersCfg = null!;
        private static ConfigEntry<bool> AutoPayBillsCfg = null!;
        private static ConfigEntry<bool> RequireEnoughMoneyCfg = null!;
        private static ConfigEntry<float> MinDelayAt2100Cfg = null!;
        private static ConfigEntry<bool> FastForwardReportCfg = null!;
        private static ConfigEntry<int> FastForwardMaxStepsCfg = null!;
        private static ConfigEntry<bool> DebugLogsCfg = null!;
        private static ConfigEntry<float> DebugLogIntervalCfg = null!;
        private static ConfigEntry<float> CustomerClearCheckIntervalCfg = null!;
        private float _nextCustomerCheckAt = 0f;
        private bool _cachedCustomersCleared = false;
        private string _cachedCustomerReason = "ok";

        // NEW: Play table un-stuck logic
        private static ConfigEntry<bool> KickPlayTableWaitersCfg = null!;
        private static ConfigEntry<float> KickRetryIntervalCfg = null!;
        private static ConfigEntry<int> KickMaxAttemptsCfg = null!;

        private enum Stage
        {
            Idle,
            OpeningReport,
            Advancing
        }

        private Stage _stage = Stage.Idle;
        private int _lastProcessedDay = -1;
        private float _stageStartedAt = -1f;
        private float _nextDebugLogAt = 0f;

        private LightManager? _lm;

        // NEW: per-night playtable kick tracking
        private int _kickAttemptCount = 0;
        private float _nextKickAt = 0f;

        // LightManager clock fields
        private static readonly FieldInfo? TimeHourField = AccessTools.Field(typeof(LightManager), "m_TimeHour");
        private static readonly FieldInfo? TimeMinField = AccessTools.Field(typeof(LightManager), "m_TimeMin");

        // EndOfDayReportScreen private fields (from your decompile)
        private static readonly FieldInfo? ReportIsLerpingField = AccessTools.Field(typeof(EndOfDayReportScreen), "m_IsLerpingNumber");
        private static readonly FieldInfo? NextDayButtonField = AccessTools.Field(typeof(EndOfDayReportScreen), "m_NextDayButton");

        private static readonly MethodInfo? OnPressGoNextButtonMethod = AccessTools.Method(typeof(EndOfDayReportScreen), "OnPressGoNextButton");
        private static readonly MethodInfo? OnPressGoNextDayMethod = AccessTools.Method(typeof(EndOfDayReportScreen), "OnPressGoNextDay");

        private void Awake()
        {
            Log = Logger;

            EnabledCfg = Config.Bind("01-General", "Enabled", true, "Enable NightManager automation.");
            WaitForCustomersCfg = Config.Bind("01-General", "WaitForCustomersToClear", true, "Do not advance the day until no customers are browsing and none are in line.");

            AutoPayBillsCfg = Config.Bind("02-Bills", "AutoPayBillsAtNight", true, "Automatically pay rent/electric/employee bills at night (before going to next day).");
            RequireEnoughMoneyCfg = Config.Bind("02-Bills", "RequireEnoughMoney", true, "Only pay bills if you have enough money for the full amount.");

            MinDelayAt2100Cfg = Config.Bind("03-Timing", "MinimumDelayAfter2100Seconds", 10.0f, "Delay after 21:00 before attempting to advance (helps avoid edge timing issues).");
            FastForwardReportCfg = Config.Bind("03-Timing", "FastForwardEndOfDayReport", true, "Automatically click through the end-of-day report to finish its number animation (prevents stuck report SFX).");
            FastForwardMaxStepsCfg = Config.Bind("03-Timing", "FastForwardMaxSteps", 20, "Safety cap for how many \"next\" clicks we simulate while fast-forwarding the report.");
            CustomerClearCheckIntervalCfg = Config.Bind("03-Timing", "CustomerClearCheckIntervalSeconds", 5.0f, "How often to re-check whether customers are cleared after 21:00. Higher = less lag.");
            // NEW configs
            KickPlayTableWaitersCfg = Config.Bind("04-PlayTables", "KickPlayTableWaitersAtClose", true,
                "At 21:00, force any play-table customers who are waiting for an opponent to stand up (calls the table's own StopTableGame). Prevents end-of-day softlocks.");
            KickRetryIntervalCfg = Config.Bind("04-PlayTables", "KickRetryIntervalSeconds", 10.0f,
                "While waiting for the shop to clear, re-scan play tables on this interval (seconds).");
            KickMaxAttemptsCfg = Config.Bind("04-PlayTables", "KickMaxAttemptsPerNight", 12,
                "Safety cap for how many play-table kick scans we do per night.");

            DebugLogsCfg = Config.Bind("99-Debug", "EnableDebugLogs", true, "Print logs explaining why the day is not advancing.");
            DebugLogIntervalCfg = Config.Bind("99-Debug", "DebugLogIntervalSeconds", 3.0f, "How often to print waiting/status logs while at end of day.");

            Logger.LogInfo("NightManager v1.0.0 loaded.");
        }

        private void Update()
        {
            if (!EnabledCfg.Value) return;
            if (!CPlayerData.m_IsShopOnceOpen) return;

            // Find LightManager once
            if (_lm == null)
            {
                _lm = UnityEngine.Object.FindObjectOfType<LightManager>();
                if (_lm == null) return;
            }
            else if (_lm == null) // Unity fake-null safety
            {
                _lm = UnityEngine.Object.FindObjectOfType<LightManager>();
                if (_lm == null) return;
            }

            int currentDay = CPlayerData.m_CurrentDay;

            // If we've already processed this day and we're idle, nothing to do
            if (_lastProcessedDay == currentDay && _stage == Stage.Idle) return;

            // Read clock
            int hour = SafeReadInt(_lm, TimeHourField, fallback: -1);
            int min = SafeReadInt(_lm, TimeMinField, fallback: -1);

            bool is2100 = (hour == 21 && min == 0);

            // Not end time: reset state
            if (!is2100)
            {
                if (_stage != Stage.Idle)
                {
                    _stage = Stage.Idle;
                    _stageStartedAt = -1f;
                }

                _nextDebugLogAt = 0f;
                _nextCustomerCheckAt = 0f;
                _cachedCustomersCleared = false;
                _cachedCustomerReason = "ok";

                // NEW: reset kick tracking when we're not at 21:00
                _kickAttemptCount = 0;
                _nextKickAt = 0f;

                return;
            }

            // Already processed this day
            if (_lastProcessedDay == currentDay)
            {
                DebugGate($"Already processed day {currentDay}. Waiting for next day.");
                return;
            }

            // Start flow
            if (_stage == Stage.Idle)
            {
                _stage = Stage.OpeningReport;
                _stageStartedAt = Time.time;

                // NEW: initialize kick schedule for the night
                _kickAttemptCount = 0;
                _nextKickAt = Time.time;

                DebugGate($"Hit 21:00. Starting end-of-day flow for day {currentDay}.");
            }

            // Delay gate
            if (Time.time - _stageStartedAt < MinDelayAt2100Cfg.Value)
            {
                DebugGate($"Waiting delay: {(MinDelayAt2100Cfg.Value - (Time.time - _stageStartedAt)):0.00}s remaining (day {currentDay})");
                return;
            }

            // NEW: Before we decide "customers not cleared", unstick any play-table waiters.
            // This does NOT force the day to end; it just makes stuck customers resume normal behavior (checkout/leave).
            if (KickPlayTableWaitersCfg.Value)
            {
                TryKickPlayTableWaitersIfDue();
            }

            // Customer gate
            if (WaitForCustomersCfg.Value)
            {
                float interval = Mathf.Clamp(CustomerClearCheckIntervalCfg.Value, 0.1f, 10f);

                if (Time.time >= _nextCustomerCheckAt)
                {
                    _nextCustomerCheckAt = Time.time + interval;
                    _cachedCustomersCleared = AreCustomersCleared(out _cachedCustomerReason);
                }

                if (!_cachedCustomersCleared)
                {
                    DebugGate($"Waiting customers: {_cachedCustomerReason} (day {currentDay})");
                    return;
                }
            }

            // Stage: open report
            if (_stage == Stage.OpeningReport)
            {
                try
                {
                    if (AutoPayBillsCfg.Value) AutoPayBills();
                }
                catch (Exception ex)
                {
                    Logger.LogError($"AutoPayBills failed (continuing anyway): {ex}");
                }

                TryOpenEndOfDayReport();

                _stage = Stage.Advancing;
                _stageStartedAt = Time.time;

                DebugGate($"Opened report (or attempted). Now advancing (day {currentDay}).");
                return;
            }

            // Stage: advance (after report is definitely open)
            if (_stage == Stage.Advancing)
            {
                if (Time.time - _stageStartedAt < 0.25f) return;

                if (!EndOfDayReportScreen.IsActive())
                {
                    DebugGate("Report not active yet. Retrying open.");
                    TryOpenEndOfDayReport();
                    return;
                }

                var reportInst = CSingleton<EndOfDayReportScreen>.Instance;
                if (reportInst == null)
                {
                    DebugGate("Report instance null. Will retry.");
                    return;
                }

                // FAST-FORWARD report if enabled
                if (FastForwardReportCfg.Value)
                    FastForwardReportToEnd(reportInst);

                // Now go next day the legit way
                if (TryPressGoNextDay(reportInst))
                {
                    _lastProcessedDay = currentDay;
                    _stage = Stage.Idle;
                    _stageStartedAt = -1f;

                    Logger.LogInfo($"Advanced to next day via EndOfDayReportScreen. Day was {currentDay}, now {CPlayerData.m_CurrentDay}.");
                    return;
                }

                DebugGate("Could not invoke GoNextDay yet. Will retry.");
            }
        }

        // =========================
        // NEW: Play table un-stuck
        // =========================
        private void TryKickPlayTableWaitersIfDue()
        {
            // Safety caps
            int maxAttempts = Mathf.Clamp(KickMaxAttemptsCfg.Value, 0, 999);
            if (maxAttempts == 0) return;
            if (_kickAttemptCount >= maxAttempts) return;

            float interval = Mathf.Max(0.25f, KickRetryIntervalCfg.Value);
            if (Time.time < _nextKickAt) return;

            _nextKickAt = Time.time + interval;
            _kickAttemptCount++;

            int kickedTables = 0;
            int kickedCustomers = 0;

            try
            {
                // Resources.FindObjectsOfTypeAll catches inactive/disabled tables too (safer in Unity mod land).
                var tables = Resources.FindObjectsOfTypeAll<InteractablePlayTable>();
                if (tables == null || tables.Length == 0) return;

                foreach (var t in tables)
                {
                    if (t == null) continue;

                    // We only want the deadlock case: table is "looking for player" (someone waiting).
                    // Using true means "find tables with player waiting".
                    bool stuckWaiting = false;
                    try
                    {
                        stuckWaiting = t.IsLookingForPlayer(findTableWithPlayerWaiting: true);
                    }
                    catch
                    {
                        // If something weird happens, skip this table
                        continue;
                    }

                    if (!stuckWaiting) continue;

                    // Optional extra guard: ensure at least 1 player present
                    int players = 0;
                    try { players = t.GetCurrentPlayerCount(); } catch { players = 0; }
                    if (players <= 0) continue;

                    // This calls StopTableGame() internally, releasing customers back to normal AI.
                    try
                    {
                        t.OnPressGoNextDay();
                        kickedTables++;
                        kickedCustomers += players;
                    }
                    catch
                    {
                        // ignore and continue; we don't want to break end-of-day
                    }
                }
            }
            catch
            {
                // swallow — don't block day progression if this fails
            }

            if (kickedTables > 0)
            {
                Logger.LogInfo($"[NightManager] PlayTable cleanup: released waiting players on {kickedTables} table(s) (~{kickedCustomers} customer(s)). Attempt {_kickAttemptCount}/{maxAttempts}.");
            }
            else
            {
                DebugGate($"PlayTable cleanup: no waiting tables found. Attempt {_kickAttemptCount}/{maxAttempts}.");
            }
        }

        // =========================
        // End-of-day report helpers
        // =========================
        private static bool TryPressGoNextDay(EndOfDayReportScreen reportInst)
        {
            try
            {
                // If still lerping, don't press go-next-day yet
                if (IsReportLerping(reportInst)) return false;

                // If next-day button isn't active yet, don't try
                if (!IsNextDayButtonActive(reportInst)) return false;

                // Call the real method
                if (OnPressGoNextDayMethod != null)
                {
                    OnPressGoNextDayMethod.Invoke(reportInst, null);
                    return true;
                }

                // Fallback: direct call
                reportInst.OnPressGoNextDay();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void FastForwardReportToEnd(EndOfDayReportScreen reportInst)
        {
            try
            {
                // If it's not lerping, we're done.
                if (!IsReportLerping(reportInst)) return;

                int max = Mathf.Clamp(FastForwardMaxStepsCfg.Value, 10, 5000);
                for (int i = 0; i < max; i++)
                {
                    // This is exactly what the screen uses to progress the report.
                    if (OnPressGoNextButtonMethod != null)
                        OnPressGoNextButtonMethod.Invoke(reportInst, null);
                    else
                        reportInst.OnPressGoNextButton();

                    // Stop as soon as the game says we're done lerping
                    if (!IsReportLerping(reportInst))
                        break;
                }
            }
            catch
            {
                // fail silently — shouldn't block next day
            }
        }

        private static bool IsReportLerping(EndOfDayReportScreen reportInst)
        {
            try
            {
                if (ReportIsLerpingField != null)
                    return (bool)ReportIsLerpingField.GetValue(reportInst);
            }
            catch { }
            return false;
        }

        private static bool IsNextDayButtonActive(EndOfDayReportScreen reportInst)
        {
            try
            {
                if (NextDayButtonField != null)
                {
                    var go = NextDayButtonField.GetValue(reportInst) as GameObject;
                    if (go != null) return go.activeSelf;
                }
            }
            catch { }
            return true; // fail open
        }

        private static int SafeReadInt(object inst, FieldInfo? fi, int fallback)
        {
            try
            {
                if (fi == null) return fallback;
                return (int)fi.GetValue(inst);
            }
            catch
            {
                return fallback;
            }
        }

        private void DebugGate(string msg)
        {
            if (!DebugLogsCfg.Value) return;

            if (Time.time >= _nextDebugLogAt)
            {
                _nextDebugLogAt = Time.time + Mathf.Max(0.5f, DebugLogIntervalCfg.Value);
                Logger.LogInfo($"[NightManager] {msg}");
            }
        }

        private static void TryOpenEndOfDayReport()
        {
            try
            {
                if (EndOfDayReportScreen.IsActive()) return;
                EndOfDayReportScreen.OpenScreen();
            }
            catch
            {
                // swallow; we will retry next Update tick
            }
        }

        /// <summary>
        /// Returns true when there are no customers browsing AND no customers in queue.
        /// </summary>
        private static bool AreCustomersCleared(out string reason)
        {
            reason = "ok";
            try
            {
                var cmType = AccessTools.TypeByName("CustomerManager");
                if (cmType == null)
                {
                    reason = "CustomerManager not found (failing open)";
                    return true;
                }

                object? cmInstance = GetCSingletonInstance(cmType);
                if (cmInstance == null)
                {
                    reason = "CustomerManager.Instance null (failing open)";
                    return true;
                }

                var customerType = AccessTools.TypeByName("Customer");
                if (customerType == null)
                {
                    reason = "Customer type not found (failing open)";
                    return true;
                }

                var lists = new List<IList>();
                foreach (var f in cmType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (!typeof(IList).IsAssignableFrom(f.FieldType)) continue;

                    if (f.GetValue(cmInstance) is IList il && il.Count > 0)
                    {
                        var first = il[0];
                        if (first != null && customerType.IsAssignableFrom(first.GetType()))
                            lists.Add(il);
                    }
                }

                if (lists.Count == 0)
                {
                    reason = "No customer lists found (failing open)";
                    return true;
                }

                int inside = 0;
                int inQueue = 0;

                var seen = new HashSet<object>();
                foreach (var il in lists)
                {
                    foreach (var obj in il)
                    {
                        if (obj == null) continue;
                        if (!seen.Add(obj)) continue;

                        if (InvokeBool(obj, "IsInsideShop")) inside++;
                        if (InvokeBool(obj, "IsInQueue")) inQueue++;
                    }
                }

                if (inside == 0 && inQueue == 0)
                    return true;

                reason = $"inside={inside}, inQueue={inQueue}";
                return false;
            }
            catch
            {
                reason = "exception while checking customers (failing open)";
                return true;
            }
        }

        private static bool InvokeBool(object obj, string methodName)
        {
            var m = obj.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (m == null || m.ReturnType != typeof(bool)) return false;
            return (bool)m.Invoke(obj, null);
        }

        private static object? GetCSingletonInstance(Type targetType)
        {
            var csingletonType = typeof(CSingleton<>).MakeGenericType(targetType);
            var prop = csingletonType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);
            if (prop != null) return prop.GetValue(null, null);

            var field = csingletonType.GetField("m_Instance", BindingFlags.Public | BindingFlags.Static);
            if (field != null) return field.GetValue(null);

            return null;
        }

        private static void AutoPayBills()
        {
            var rent = CPlayerData.GetBill(EBillType.Rent);
            var elec = CPlayerData.GetBill(EBillType.Electric);
            var emp = CPlayerData.GetBill(EBillType.Employee);

            float rentAmt = (rent != null && rent.amountToPay > 0f) ? rent.amountToPay : 0f;
            float elecAmt = (elec != null && elec.amountToPay > 0f) ? elec.amountToPay : 0f;
            float empAmt = (emp != null && emp.amountToPay > 0f) ? emp.amountToPay : 0f;

            float total = rentAmt + elecAmt + empAmt;
            if (total <= 0f) return;

            bool canAfford = CPlayerData.m_CoinAmountDouble >= (double)total;
            if (RequireEnoughMoneyCfg.Value && !canAfford) return;

            if (rentAmt > 0f) PriceChangeManager.AddTransaction(-rentAmt, ETransactionType.PayBillRent, 0, 0, null);
            if (elecAmt > 0f) PriceChangeManager.AddTransaction(-elecAmt, ETransactionType.PayBillElectric, 0, 0, null);
            if (empAmt > 0f) PriceChangeManager.AddTransaction(-empAmt, ETransactionType.WorkerSalary, 0, 0, null);

            CEventManager.QueueEvent(new CEventPlayer_ReduceCoin(total, false));

            CPlayerData.m_GameReportDataCollect.rentCost -= rentAmt;
            CPlayerData.m_GameReportDataCollectPermanent.rentCost -= rentAmt;

            CPlayerData.m_GameReportDataCollect.billCost -= elecAmt;
            CPlayerData.m_GameReportDataCollectPermanent.billCost -= elecAmt;

            CPlayerData.m_GameReportDataCollect.employeeCost -= empAmt;
            CPlayerData.m_GameReportDataCollectPermanent.employeeCost -= empAmt;

            if (rentAmt > 0f) CPlayerData.SetBill(EBillType.Rent, 0, 0f);
            if (elecAmt > 0f) CPlayerData.SetBill(EBillType.Electric, 0, 0f);
            if (empAmt > 0f) CPlayerData.SetBill(EBillType.Employee, 0, 0f);

            Log.LogInfo($"Auto-paid bills: Rent={rentAmt:F2}, Electric={elecAmt:F2}, Employee={empAmt:F2} (Total={total:F2})");
        }
    }
}