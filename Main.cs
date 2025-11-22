
using AutoPOE.Logic;
using AutoPOE.UI;
using ExileCore;
using ExileCore.PoEMemory;
using ExileCore.PoEMemory.Components;
using ExileCore.PoEMemory.Elements.InventoryElements;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.Shared.Enums;
using ExileCore.Shared.Helpers;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace AutoPOE
{
    public class Main : BaseSettingsPlugin<Settings>
    {
        private bool _wasInSimulacrum = false;
        private string _lastSimulacrumAreaName;

        // Managers
        public SequenceManager _sequenceManager; // Made public for debug access
        private EquipmentCalibrationManager _calibrationManager;
        private DebugRenderer _debugRenderer;
        private SimulacrumStatsRenderer _simulacrumStatsRenderer;

        public override bool Initialise()
        {
            this.Name = "Auto POE";

            Core.Initialize(GameController, Settings, Graphics, this);
            Core.ConfigDirectory = ConfigDirectory;

            // Initialize sequence manager
            _sequenceManager = new SequenceManager();

            // Initialize equipment calibration manager
            _calibrationManager = new EquipmentCalibrationManager(
                GameController,
                Graphics,
                Settings,
                ConfigDirectory,
                LogMessage,
                LogError
            );
            _calibrationManager.Initialize();

            // Sync calibration positions to Core
            Core.EquipmentSlotPositions = _calibrationManager.EquipmentPositions
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

            // Initialize debug renderer
            _debugRenderer = new DebugRenderer(
                GameController,
                Graphics,
                Settings,
                _calibrationManager
            );

            // Initialize Simulacrum stats renderer
            _simulacrumStatsRenderer = new SimulacrumStatsRenderer(
                GameController,
                Graphics
            );

            // Set up button callbacks
            Settings.Debug.ForceApplyIncubators.OnPressed = () => _ = ApplyIncubatorsManually();

            Settings.ConfigureSkills();
            return base.Initialise();
        }

        public override Job Tick()
        {
            if (!Core.IsBotRunning || !Settings.Enable || !GameController.InGame)
                return base.Tick();

            if (GameController.IsLoading)
                return base.Tick();

            _sequenceManager.Tick(Core.Settings.FarmMethod);

            return base.Tick();
        }

        public override void Render()
        {
            if (!Settings.Enable || !GameController.InGame || GameController.IngameState.Data == null)
                return;

            if (Settings.StartBot.PressedOnce())
            {
                _sequenceManager.ResetScarabTraderSequence();
                Core.IsBotRunning = !Core.IsBotRunning;
            }

            // Update incubator status (needed for debug display even when bot isn't running)
            SimulacrumState.UpdateIncubatorStatus();

            _sequenceManager.Render(Core.Settings.FarmMethod);

            var drawPos = new System.Numerics.Vector2(450, 100);

            // Simulacrum stats display
            if (Core.Settings.FarmMethod == GameConstants.FarmMethods.Simulacrum)
            {
                _simulacrumStatsRenderer.RenderStats(drawPos);
                drawPos.X -= 400; // Adjust position for debug info below
            }

            // Debug Mode Display
            float debugEndY = drawPos.Y;
            if (Settings.Debug.EnableDebugMode)
            {
                // drawPos.Y += 280;
                debugEndY = _debugRenderer.RenderDebugInfo(drawPos, _sequenceManager);
            }

            // Calibration Mode
            if (Settings.Calibration.CalibrateEquipment)
            {
                _calibrationManager.Update();
                _calibrationManager.RenderCalibrationMode(debugEndY);

                // Sync calibration positions to Core
                Core.EquipmentSlotPositions = _calibrationManager.EquipmentPositions
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
            }
        }

        async public override void AreaChange(AreaInstance area)
        {
            var isInSimulacrum = !area.IsHideout;
            if (_wasInSimulacrum && !isInSimulacrum)
            {
                var wavesCompleted = SimulacrumState.CurrentWave;
                var durationSeconds = SimulacrumState.CurrentRunDuration.TotalSeconds;
                SimulacrumState.RecordRun(wavesCompleted, durationSeconds);

                // Classify how we exited the last Simulacrum run so CreateMapAction
                // can decide whether to resume via an existing portal or start a new map.
                if (SimulacrumState.LastExitWasByLeaveAction)
                {
                    // Left the map intentionally via portal (LeaveMapAction)
                    SimulacrumState.LastExitWasProper = true;
                }
                else
                {
                    // Exit was by death or some external/manual action
                    SimulacrumState.LastExitWasProper = false;
                }

                TrySendSimulacrumSummary(wavesCompleted, durationSeconds);

                // Flush path debug data for the run we just finished
                try
                {
                    PathDebugLogger.FlushCurrentRun();
                }
                catch
                {
                    // Non-critical
                }

                // Persist combat zone exploration for the Simulacrum area we just left
                try
                {
                    if (!string.IsNullOrWhiteSpace(_lastSimulacrumAreaName))
                    {
                        var zones = SimulacrumState.GetCombatZoneCentersSnapshot();
                        if (zones != null && zones.Count > 0)
                        {
                            MapExploreCache.MergeZones(_lastSimulacrumAreaName, zones);
                            LogMessage($"[MapCache] Saved {zones.Count} zones for {_lastSimulacrumAreaName}");

                            // Also save a per-run snapshot file for offline analysis
                            MapExploreCache.SaveRunSnapshot(_lastSimulacrumAreaName, zones);
                        }
                    }
                }
                catch
                {
                    // Non-critical
                }

                _lastSimulacrumAreaName = null;
            }

            // Just entered a Simulacrum area from hideout → save initial position as leave point
            if (!_wasInSimulacrum && isInSimulacrum)
            {
                try
                {
                    var areaName = area.Name;
                    if (GameConstants.SimulacrumAreas.IsSimulacrumArea(areaName))
                    {
                        var pos = GameController.Player.GridPosNum;
                        LeavePositionCache.SaveLeavePosition(areaName, pos);
                        LogMessage($"[LeaveCache] Saved leave position for {areaName} at {pos}");
                        _lastSimulacrumAreaName = areaName;

                        // Start collecting path debug data for this Simulacrum run
                        PathDebugLogger.StartNewRun(areaName);
                    }
                }
                catch
                {
                    // Non-critical
                }
            }

            _wasInSimulacrum = isInSimulacrum;


            Core.AreaChanged();
            SimulacrumState.AreaChanged();
            Settings.ConfigureSkills();

            // Bring window to front after area change
            await Task.Delay(100);
            // Controls.BringGameWindowToFront();
        }

        /// <summary>
        /// Sends a Discord summary when a Simulacrum run finishes (15/15 waves).
        /// </summary>
        private void TrySendSimulacrumSummary(int wavesCompleted, double durationSeconds)
        {
            try
            {
                if (SimulacrumState.SummarySentThisRun)
                    return;

                if (Core.Settings.FarmMethod != GameConstants.FarmMethods.Simulacrum)
                    return;

                if (wavesCompleted < 15)
                    return;

                // Ignore extremely short runs and prevent duplicate spam
                if (durationSeconds < 60)
                    return;

                var nowUtc = System.DateTime.UtcNow;
                if (SimulacrumState.LastSummarySentAt.HasValue &&
                    (nowUtc - SimulacrumState.LastSummarySentAt.Value).TotalSeconds < 60)
                    return;

                var runTime = System.TimeSpan.FromSeconds(durationSeconds);
                System.DateTime thaiNow;

                try
                {
                    var thaiZone = System.TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time");
                    thaiNow = System.TimeZoneInfo.ConvertTimeFromUtc(nowUtc, thaiZone);
                }
                catch
                {
                    thaiNow = System.DateTime.Now;
                }

                var sb = new StringBuilder();
                sb.AppendLine("[AutoPOE] Simulacrum Run Summary");
                sb.AppendLine($"เวฟ: {wavesCompleted}/15");
                sb.AppendLine($"ใช้เวลา: {runTime:mm\\:ss} นาที");
                sb.AppendLine($"จบเวลา (TH): {thaiNow:dd/MM HH:mm:ss}");

                var lootNames = SimulacrumState.LootNames;
                if (lootNames.Count == 0)
                {
                    sb.AppendLine("Loot:");
                    sb.AppendLine("- (No items recorded)");
                }
                else
                {
                    sb.AppendLine("Loot:");

                    var grouped = lootNames
                        .GroupBy(n => n)
                        .OrderByDescending(g => g.Count())
                        .ThenBy(g => g.Key);

                    foreach (var group in grouped)
                    {
                        sb.AppendLine($"- {group.Key} x{group.Count()}");
                    }
                }

                var message = sb.ToString().TrimEnd();

                Webhook.DiscordNotify(message);
                SimulacrumState.SummarySentThisRun = true;
                SimulacrumState.LastSummarySentAt = nowUtc;
            }
            catch
            {
                // Never let webhook issues break the plugin
            }
        }

        /// <summary>
        /// Manually applies incubators from stash to equipment.
        /// Triggered by the "Force Apply Incubators" button in debug settings.
        /// </summary>
        private async Task ApplyIncubatorsManually()
        {
            try
            {
                LogMessage("Manual incubator application started...");

                // Validate prerequisites
                if (!GameController.IngameState.IngameUi.StashElement.IsVisible)
                {
                    LogError("Stash must be open to apply incubators");
                    return;
                }

                if (!GameController.IngameState.IngameUi.InventoryPanel.IsVisible)
                {
                    LogError("Inventory must be open to apply incubators");
                    return;
                }

                if (!Core.HasIncubators)
                {
                    LogMessage("No incubators found in stash or inventory");
                    return;
                }

                // Use the StoreItemsAction logic via reflection
                var storeAction = new Logic.Actions.StoreItemsAction();

                int applied = 0;
                const int maxAttempts = 20;

                for (int i = 0; i < maxAttempts; i++)
                {
                    var applyMethod = storeAction.GetType()
                        .GetMethod("ApplyAnyIncubator", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

                    if (applyMethod != null)
                    {
                        var task = (Task<bool>)applyMethod.Invoke(storeAction, null);
                        var success = await task;

                        if (success)
                        {
                            applied++;
                            LogMessage($"Applied incubator {applied}");
                            await Task.Delay(400);
                        }
                        else
                        {
                            LogMessage($"No more incubators to apply (applied {applied} total)");
                            break;
                        }
                    }
                    else
                    {
                        LogError("Failed to access ApplyAnyIncubator method");
                        break;
                    }
                }

                if (applied > 0)
                {
                    LogMessage($"Manual incubator application complete: {applied} incubators applied");
                }
            }
            catch (Exception ex)
            {
                LogError($"Error during manual incubator application: {ex.Message}");
            }
        }
    }
}
