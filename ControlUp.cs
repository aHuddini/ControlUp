using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Plugins;
using ControlUp.Common;
using ControlUp.Dialogs;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace ControlUp
{
    public class ControlUpPlugin : GenericPlugin
    {
        private static readonly ILogger Logger = LogManager.GetLogger();

        // Connection state tracking (for NewConnectionOnly mode)
        private bool _controllerWasConnected = false;

        // Popup state
        private volatile bool _popupShowing = false;
        private DateTime _dialogClosedTime = DateTime.MinValue;

        // Hotkey tracking via SDK events
        private HashSet<ControllerInput> _pressedButtons = new HashSet<ControllerInput>();
        private volatile bool _hotkeyTriggered = false;
        private DateTime _hotkeyPressStartTime = DateTime.MinValue;
        private bool _hotkeyLongPressTriggered = false;
        private string _currentHotkeyControllerName = null;  // Name of controller currently pressing hotkey combo
        private DispatcherTimer _longPressTimer = null;

        // Active dialog reference for forwarding controller input
        private ControllerDetectedDialog _activeDialog = null;

        // Logging
        private FileLogger _fileLogger;

        // Detection sound (played by UniPlaySong — see SoundTriggerService)
        private SoundTriggerService _soundTrigger;

        public ControlUpSettingsViewModel Settings { get; private set; }

        // Track settings for change detection
        private FullscreenTriggerMode _lastTriggerMode;
        private bool _lastEnableHotkey;

        private bool _gameRunning = false;

        // Fullscreen: minimize when the last controller disconnects, restore on reconnect
        private DispatcherTimer _minimizeTimer = null;
        private bool _minimizedByControlUp = false;

        public ControlUpPlugin(IPlayniteAPI playniteAPI) : base(playniteAPI)
        {
            try
            {
                var extensionPath = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                _fileLogger = new FileLogger(extensionPath);
                var version = Assembly.GetExecutingAssembly().GetName().Version;
                _fileLogger.Info($"=== ControlUp v{version} Starting (SDK 6.16 event-based) ===");

                ControllerDetectedDialog.Logger = _fileLogger;
            }
            catch
            {
                // Continue without file logger
            }

            Properties = new GenericPluginProperties { HasSettings = true };
            Settings = new ControlUpSettingsViewModel(this, PlayniteApi);
            _soundTrigger = new SoundTriggerService(PlayniteApi, _fileLogger);

            AddSettingsSupport(new AddSettingsSupportArgs
            {
                SourceName = "ControlUp",
                SettingsRoot = $"{nameof(Settings)}.{nameof(Settings.Settings)}"
            });

            // Sync toast notification settings
            NotifierHelper.SyncSettings(Settings.Settings);
        }

        public override Guid Id => Guid.Parse("8d646e1b-c919-49d7-be40-5ef9960064bc");

        public override void OnGameStarted(OnGameStartedEventArgs args)
        {
            _gameRunning = true;
            // Playnite manages its own window around games from here on
            StopMinimizeTimer();
            _minimizedByControlUp = false;
            _fileLogger?.Info($"Game started: {args.Game?.Name}");
        }

        public override void OnGameStopped(OnGameStoppedEventArgs args)
        {
            _gameRunning = false;
            _fileLogger?.Info($"Game stopped: {args.Game?.Name}");
        }
        
        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            var currentMode = PlayniteApi.ApplicationInfo.Mode;
            var triggerMode = Settings.Settings.FullscreenTriggerMode;

            _fileLogger?.Info($"=== Application Started - Mode: {currentMode} ===");
            _fileLogger?.Info($"Settings: TriggerMode={triggerMode}, Hotkey={Settings.Settings.EnableHotkey}, HotkeyCombo={Settings.Settings.HotkeyCombo}");

            if (currentMode == ApplicationMode.Fullscreen)
            {
                _fileLogger?.Info("Already in fullscreen mode, monitoring disabled");
                return;
            }

            // Check initial controller state using SDK API + HID fallback
            var connectedControllers = PlayniteApi.GetConnectedControllers();
            bool sdkConnected = connectedControllers != null && connectedControllers.Count > 0;
            bool hidConnected = HidControllerDetector.IsAnyControllerConnected();
            _controllerWasConnected = sdkConnected || hidConnected;
            
            // Get controller name from SDK or HID (HID includes connection type)
            string controllerName = null;
            if (sdkConnected && connectedControllers.Count > 0)
            {
                controllerName = connectedControllers[0].Name;
            }
            else if (hidConnected)
            {
                var hidControllers = HidControllerDetector.GetConnectedControllers();
                if (hidControllers.Count > 0)
                    controllerName = hidControllers[0].DisplayName;  // Includes "(USB)" or "(Bluetooth)"
            }

            _fileLogger?.Info($"Initial controller state: SDK={sdkConnected}, HID={hidConnected}, Name={controllerName}");

            // Store current settings for change detection
            _lastTriggerMode = triggerMode;
            _lastEnableHotkey = Settings.Settings.EnableHotkey;

            // Handle startup trigger modes
            if (triggerMode == FullscreenTriggerMode.StartupOnly)
            {
                if (_controllerWasConnected)
                {
                    _fileLogger?.Info("StartupOnly mode: Controller detected, triggering fullscreen");
                    PlayTriggerSound(FullscreenTriggerSource.Connection);
                    DelayedTrigger(500, () => TriggerFullscreenSwitch(FullscreenTriggerSource.Connection, controllerName));
                }
                return;
            }

            if (_controllerWasConnected && triggerMode == FullscreenTriggerMode.AnyControllerAnytime)
            {
                _fileLogger?.Info("AnyControllerAnytime: Controller already connected at startup, triggering fullscreen");
                PlayTriggerSound(FullscreenTriggerSource.Connection);
                DelayedTrigger(500, () => TriggerFullscreenSwitch(FullscreenTriggerSource.Connection, controllerName));
            }

            // SDK events handle connection detection - no polling needed
        }

        public override void OnApplicationStopped(OnApplicationStoppedEventArgs args)
        {
            _fileLogger?.Info("=== Application Stopped ===");
        }

        public override ISettings GetSettings(bool firstRunSettings) => Settings;

        public override System.Windows.Controls.UserControl GetSettingsView(bool firstRunView)
        {
            return new ControlUpSettingsView(Settings);
        }

        /// <summary>
        /// SDK callback - fired when a controller is connected.
        /// This is the primary mechanism for connection detection.
        /// </summary>
        public override void OnControllerConnected(OnControllerConnectedArgs args)
        {
            var controllerName = args.Controller?.Name;
            var controllerId = args.Controller?.InstanceId;
            _fileLogger?.Info($"SDK OnControllerConnected: '{controllerName}' (ID: {controllerId})");

            if (PlayniteApi.ApplicationInfo.Mode == ApplicationMode.Fullscreen)
            {
                OnFullscreenControllerConnected();
                return;
            }

            // Don't trigger if popup showing, game already running or disabled
            if (_popupShowing || _gameRunning)
            {
                _fileLogger?.Info("Ignoring connection - popup showing or game running");
                return;
            }

            var triggerMode = Settings.Settings.FullscreenTriggerMode;
            if (triggerMode == FullscreenTriggerMode.Disabled ||
                triggerMode == FullscreenTriggerMode.StartupOnly)
            {
                _fileLogger?.Info($"Ignoring connection - trigger mode is {triggerMode}");
                _controllerWasConnected = true;
                return;
            }

            // NewConnectionOnly: only trigger if wasn't connected before
            // AnyControllerAnytime: always trigger
            bool shouldTrigger = triggerMode == FullscreenTriggerMode.AnyControllerAnytime ||
                                 (triggerMode == FullscreenTriggerMode.NewConnectionOnly && !_controllerWasConnected);

            _controllerWasConnected = true;

            if (shouldTrigger)
            {
                // Delay popup slightly to allow Playnite's SDL input to fully initialize the controller
                // This ensures button events will work in the dialog
                var name = controllerName;
                _fileLogger?.Info($"Triggering fullscreen switch for controller: {name} (with 300ms delay for SDL init)");
                PlayTriggerSound(FullscreenTriggerSource.Connection);  // before the SDL-init delay below
                DelayedTrigger(300, () => TriggerFullscreenSwitch(FullscreenTriggerSource.Connection, name));
            }
        }

        /// <summary>
        /// SDK callback - fired when a controller is disconnected.
        /// </summary>
        public override void OnControllerDisconnected(OnControllerDisconnectedArgs args)
        {
            var controllerName = args.Controller?.Name;
            _fileLogger?.Info($"SDK OnControllerDisconnected: {controllerName}");

            if (PlayniteApi.ApplicationInfo.Mode == ApplicationMode.Fullscreen)
            {
                OnFullscreenControllerDisconnected();
                return;
            }

            // Check if any controllers are still connected
            var connectedControllers = PlayniteApi.GetConnectedControllers();
            bool anyConnected = (connectedControllers != null && connectedControllers.Count > 0) ||
                               HidControllerDetector.IsAnyControllerConnected();

            if (!anyConnected)
            {
                _fileLogger?.Info("All controllers disconnected - ready for reconnection");
                _controllerWasConnected = false;
            }
        }

        /// <summary>
        /// SDK-only check (no HID fallback): HID also sees devices Playnite ignores, like pads disabled
        /// in Playnite's settings or virtual devices, which would keep Fullscreen from ever minimizing.
        /// </summary>
        private bool AnyEnabledControllerConnected()
        {
            var controllers = PlayniteApi.GetConnectedControllers();
            return controllers != null && controllers.Any(c => c.Enabled);
        }

        private void OnFullscreenControllerDisconnected()
        {
            if (!Settings.Settings.MinimizeOnDisconnectInFullscreen || _gameRunning || AnyEnabledControllerConnected())
                return;

            int delayMs = Settings.Settings.MinimizeOnDisconnectDelaySeconds * 1000;
            _fileLogger?.Info($"Fullscreen: all controllers disconnected - minimizing in {delayMs}ms");
            StopMinimizeTimer();
            _minimizeTimer = DelayedTrigger(delayMs, () =>
            {
                _minimizeTimer = null;
                // Re-check: a game may have started during the grace period
                if (_gameRunning || AnyEnabledControllerConnected())
                    return;

                var window = Application.Current?.MainWindow;
                if (window == null || window.WindowState == WindowState.Minimized)
                    return;

                _fileLogger?.Info("Fullscreen: minimizing Playnite");
                window.WindowState = WindowState.Minimized;
                _minimizedByControlUp = true;
            });
        }

        private void OnFullscreenControllerConnected()
        {
            // A reconnect inside the grace period cancels the pending minimize
            StopMinimizeTimer();

            if (!_minimizedByControlUp || !Settings.Settings.RestoreOnReconnectInFullscreen || _gameRunning)
                return;

            _minimizedByControlUp = false;
            if (Application.Current?.MainWindow?.WindowState != WindowState.Minimized)
                return;

            // Launching the fullscreen exe again makes the running instance restore itself through
            // Playnite's own window restore, which handles the foreground lock a plain Activate() can't.
            _fileLogger?.Info("Fullscreen: controller reconnected - restoring Playnite");
            StartPlayniteProcess("Playnite.FullscreenApp.exe");
        }

        private void StopMinimizeTimer()
        {
            _minimizeTimer?.Stop();
            _minimizeTimer = null;
        }

        /// <summary>
        /// SDK callback - receives all controller button events from Playnite's SDL input system.
        /// </summary>
        public override void OnDesktopControllerButtonStateChanged(OnControllerButtonStateChangedArgs args)
        {
            // Log controller info for diagnostics
            var ctrlName = args.Controller?.Name ?? "null";
            var ctrlId = args.Controller?.InstanceId;
            _fileLogger?.Debug($"Button event: {args.Button} {args.State} from '{ctrlName}' (ID:{ctrlId})");

            // Forward to active dialog if showing
            // Use BeginInvoke (async) to avoid deadlock with ShowDialog blocking the UI thread
            if (_activeDialog != null && _popupShowing)
            {
                try
                {
                    var button = args.Button;
                    var state = args.State;
                    var dialog = _activeDialog;
                    _fileLogger?.Debug($"Forwarding {button} {state} to dialog");
                    Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                    {
                        _fileLogger?.Debug($"BeginInvoke executing for {button} {state}");
                        dialog?.HandleControllerInput(button, state);
                    }));
                }
                catch (Exception ex)
                {
                    _fileLogger?.Error($"Error forwarding to dialog: {ex.Message}");
                }
                return;
            }

            // Track button states for hotkey combo detection
            // Get controller name - enrich generic "XInput Controller #X" names with better info from SDK
            string controllerName = GetEnrichedControllerName(args.Controller?.Name, args.Controller?.InstanceId);

            if (args.State == ControllerInputState.Pressed)
            {
                _pressedButtons.Add(args.Button);
            }
            else
            {
                _pressedButtons.Remove(args.Button);
                _hotkeyTriggered = false;
                _hotkeyPressStartTime = DateTime.MinValue;
                _hotkeyLongPressTriggered = false;
                _currentHotkeyControllerName = null;
                StopLongPressTimer();
            }

            // Don't check hotkeys if disabled or already in fullscreen
            if (!Settings.Settings.EnableHotkey ||
                PlayniteApi.ApplicationInfo.Mode == ApplicationMode.Fullscreen ||
                _popupShowing)
            {
                return;
            }

            // Prevent immediate re-trigger after dialog closes (0 = no cooldown)
            int cooldownMs = Settings.Settings.HotkeyCooldownMs;
            if (cooldownMs > 0 && (DateTime.Now - _dialogClosedTime).TotalMilliseconds < cooldownMs)
            {
                return;
            }

            // Check for hotkey combo
            if (IsHotkeyComboPressed())
            {
                bool requireLongPress = Settings.Settings.RequireLongPress;

                // Store controller name when combo is first detected (use for long press)
                if (_currentHotkeyControllerName == null && !string.IsNullOrEmpty(controllerName))
                {
                    _currentHotkeyControllerName = controllerName;
                }

                if (requireLongPress)
                {
                    // Start long press timer if not already running
                    if (_longPressTimer == null && !_hotkeyLongPressTriggered)
                    {
                        int longPressDelayMs = Settings.Settings.LongPressDelayMs;
                        _hotkeyPressStartTime = DateTime.Now;
                        _fileLogger?.Debug($"Hotkey combo held - starting long press timer ({longPressDelayMs}ms required), controller: {_currentHotkeyControllerName}");

                        // Create timer to check long press completion
                        _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                        _longPressTimer.Tick += OnLongPressTimerTick;
                        _longPressTimer.Start();
                    }
                }
                else
                {
                    // Instant tap mode - use name from current event
                    if (!_hotkeyTriggered)
                    {
                        _hotkeyTriggered = true;

                        var nameToUse = !string.IsNullOrEmpty(controllerName) ? controllerName : _currentHotkeyControllerName;
                        _fileLogger?.Info($"Hotkey {Settings.Settings.HotkeyCombo} detected via SDK (controller: {nameToUse})");

                        // Sound before the pop-up: the pop-up is an in-process window, so anything
                        // queued after it lands second.
                        PlayTriggerSound(FullscreenTriggerSource.Hotkey);

                        Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
                        {
                            TriggerFullscreenSwitch(FullscreenTriggerSource.Hotkey, nameToUse);
                        }));
                    }
                }
            }
            else
            {
                // Combo no longer pressed - stop long press timer and clear controller name
                _currentHotkeyControllerName = null;
                StopLongPressTimer();
            }
        }

        private void OnLongPressTimerTick(object sender, EventArgs e)
        {
            // Check if combo is still pressed
            if (!IsHotkeyComboPressed())
            {
                _fileLogger?.Debug("Long press cancelled - combo released");
                _currentHotkeyControllerName = null;
                StopLongPressTimer();
                return;
            }

            // Check if long press duration reached
            int longPressDelayMs = Settings.Settings.LongPressDelayMs;
            double heldMs = (DateTime.Now - _hotkeyPressStartTime).TotalMilliseconds;

            if (heldMs >= longPressDelayMs && !_hotkeyLongPressTriggered)
            {
                _hotkeyLongPressTriggered = true;
                var controllerName = _currentHotkeyControllerName;
                _fileLogger?.Info($"Hotkey {Settings.Settings.HotkeyCombo} long-pressed for {heldMs:F0}ms (controller: {controllerName})");
                PlayTriggerSound(FullscreenTriggerSource.Hotkey);
                StopLongPressTimer();
                TriggerFullscreenSwitch(FullscreenTriggerSource.Hotkey, controllerName);
            }
        }

        private void StopLongPressTimer()
        {
            if (_longPressTimer != null)
            {
                _longPressTimer.Stop();
                _longPressTimer.Tick -= OnLongPressTimerTick;
                _longPressTimer = null;
            }
        }

        /// <summary>
        /// Gets a better controller name when the SDK returns generic "XInput Controller #X".
        /// Falls back to SDK's GetConnectedControllers() which has proper names from SDL database.
        /// </summary>
        private string GetEnrichedControllerName(string eventName, int? instanceId)
        {
            // If we got a good name from the event, use it
            if (!string.IsNullOrEmpty(eventName) && !eventName.StartsWith("XInput Controller"))
            {
                return eventName;
            }

            // Try to get a better name from GetConnectedControllers()
            try
            {
                var controllers = PlayniteApi.GetConnectedControllers();
                if (controllers != null && controllers.Count > 0)
                {
                    // If we have an instance ID, try to match it
                    if (instanceId.HasValue)
                    {
                        var match = controllers.FirstOrDefault(c => c.InstanceId == instanceId.Value);
                        if (match != null && !string.IsNullOrEmpty(match.Name) && !match.Name.StartsWith("XInput Controller"))
                        {
                            _fileLogger?.Debug($"Enriched controller name: '{eventName}' -> '{match.Name}' (matched by ID {instanceId})");
                            return match.Name;
                        }
                    }

                    // Otherwise, find the first controller with a non-generic name
                    var betterName = controllers.FirstOrDefault(c => !string.IsNullOrEmpty(c.Name) && !c.Name.StartsWith("XInput Controller"));
                    if (betterName != null)
                    {
                        _fileLogger?.Debug($"Enriched controller name: '{eventName}' -> '{betterName.Name}' (first non-XInput)");
                        return betterName.Name;
                    }
                }
            }
            catch (Exception ex)
            {
                _fileLogger?.Debug($"Error enriching controller name: {ex.Message}");
            }

            // Fall back to the original name
            return eventName;
        }

        private bool IsHotkeyComboPressed()
        {
            switch (Settings.Settings.HotkeyCombo)
            {
                case ControllerHotkey.StartPlusRB:
                    return _pressedButtons.Contains(ControllerInput.Start) &&
                           _pressedButtons.Contains(ControllerInput.RightShoulder);
                case ControllerHotkey.StartPlusLB:
                    return _pressedButtons.Contains(ControllerInput.Start) &&
                           _pressedButtons.Contains(ControllerInput.LeftShoulder);
                case ControllerHotkey.StartPlusBack:
                    return _pressedButtons.Contains(ControllerInput.Start) &&
                           _pressedButtons.Contains(ControllerInput.Back);
                case ControllerHotkey.BackPlusStart:
                    return _pressedButtons.Contains(ControllerInput.Back) &&
                           _pressedButtons.Contains(ControllerInput.Start);
                case ControllerHotkey.BackPlusRB:
                    return _pressedButtons.Contains(ControllerInput.Back) &&
                           _pressedButtons.Contains(ControllerInput.RightShoulder);
                case ControllerHotkey.BackPlusLB:
                    return _pressedButtons.Contains(ControllerInput.Back) &&
                           _pressedButtons.Contains(ControllerInput.LeftShoulder);
                case ControllerHotkey.GuidePlusStart:
                    return _pressedButtons.Contains(ControllerInput.Guide) &&
                           _pressedButtons.Contains(ControllerInput.Start);
                case ControllerHotkey.GuidePlusBack:
                    return _pressedButtons.Contains(ControllerInput.Guide) &&
                           _pressedButtons.Contains(ControllerInput.Back);
                case ControllerHotkey.GuidePlusRB:
                    return _pressedButtons.Contains(ControllerInput.Guide) &&
                           _pressedButtons.Contains(ControllerInput.RightShoulder);
                case ControllerHotkey.GuidePlusLB:
                    return _pressedButtons.Contains(ControllerInput.Guide) &&
                           _pressedButtons.Contains(ControllerInput.LeftShoulder);
                case ControllerHotkey.LBPlusRB:
                    return _pressedButtons.Contains(ControllerInput.LeftShoulder) &&
                           _pressedButtons.Contains(ControllerInput.RightShoulder);
                case ControllerHotkey.LBPlusRBPlusStart:
                    return _pressedButtons.Contains(ControllerInput.LeftShoulder) &&
                           _pressedButtons.Contains(ControllerInput.RightShoulder) &&
                           _pressedButtons.Contains(ControllerInput.Start);
                case ControllerHotkey.LBPlusRBPlusBack:
                    return _pressedButtons.Contains(ControllerInput.LeftShoulder) &&
                           _pressedButtons.Contains(ControllerInput.RightShoulder) &&
                           _pressedButtons.Contains(ControllerInput.Back);
                case ControllerHotkey.Guide:
                    return _pressedButtons.Contains(ControllerInput.Guide);
                case ControllerHotkey.Back:
                    return _pressedButtons.Contains(ControllerInput.Back);
                case ControllerHotkey.Start:
                    return _pressedButtons.Contains(ControllerInput.Start);
                default:
                    return false;
            }
        }

        private DispatcherTimer DelayedTrigger(int delayMs, Action action)
        {
            DispatcherTimer timer = null;
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
            EventHandler handler = null;
            handler = (s, e) =>
            {
                timer.Stop();
                timer.Tick -= handler;
                action();
            };
            timer.Tick += handler;
            timer.Start();
            return timer;
        }

        private void TriggerFullscreenSwitch(FullscreenTriggerSource source, string controllerName = null)
        {
            _popupShowing = true;
            _fileLogger?.Info($"TriggerFullscreenSwitch: source={source}, controller={controllerName}");

            try
            {
                bool skipPopup = source == FullscreenTriggerSource.Connection
                    ? Settings.Settings.SkipPopupOnConnection
                    : Settings.Settings.SkipPopupOnHotkey;

                if (skipPopup)
                {
                    _fileLogger?.Info($"Skipping popup, switching directly to fullscreen");

                    // Show toast notification for auto-switch feedback
                    NotifierHelper.SyncSettings(Settings.Settings);
                    bool hideName = Settings.Settings.HideControllerName;
                    string toastMessage = source == FullscreenTriggerSource.Hotkey
                        ? "Hotkey triggered - switching to Fullscreen Mode"
                        : (!hideName && !string.IsNullOrEmpty(controllerName))
                            ? $"{controllerName} connected - switching to Fullscreen Mode"
                            : "Controller connected - switching to Fullscreen Mode";
                    NotifierHelper.ShowInfo(toastMessage, "ControlUp");

                    SwitchToFullscreen();
                    _popupShowing = false;
                }
                else
                {
                    _activeDialog = new ControllerDetectedDialog(Settings.Settings, source, controllerName);
                    var result = _activeDialog.ShowDialog();

                    _pressedButtons.Clear();
                    _dialogClosedTime = DateTime.Now;
                    _hotkeyTriggered = false;
                    _hotkeyPressStartTime = DateTime.MinValue;
                    _hotkeyLongPressTriggered = false;

                    _fileLogger?.Info($"Dialog closed: result={result}, UserSelectedYes={_activeDialog?.UserSelectedYes}");
                    _popupShowing = false;

                    if (result == true && _activeDialog.UserSelectedYes)
                    {
                        _fileLogger?.Info("User selected Yes - switching to fullscreen");
                        DelayedTrigger(50, () => SwitchToFullscreen());
                    }

                    _activeDialog = null;
                }
            }
            catch (Exception ex)
            {
                _fileLogger?.Error($"Error triggering fullscreen: {ex.Message}");
                Logger.Error(ex, "ControlUp: Error triggering fullscreen switch");
                _popupShowing = false;
                _activeDialog = null;
            }
        }

        /// <summary>Plays the detection sound, if the user enabled it for this trigger source.</summary>
        private void PlayTriggerSound(FullscreenTriggerSource source)
        {
            bool enabled = source == FullscreenTriggerSource.Hotkey
                ? Settings.Settings.EnableHotkeySound
                : Settings.Settings.EnableDetectSound;

            if (enabled)
                _soundTrigger?.PlayDetectSound();
        }

        private void SwitchToFullscreen()
        {
            if (Settings.Settings.UseAlternativeFullscreenSwitch)
            {
                // Alternative method: tells the running Playnite instance to switch modes via CLI flag.
                // Use this if the default method causes crashes due to extension incompatibility.
                StartPlayniteProcess("Playnite.DesktopApp.exe", "--startfullscreen --hidesplashscreen");
            }
            else
            {
                // Default method: launch the fullscreen app directly
                StartPlayniteProcess("Playnite.FullscreenApp.exe");
            }
        }

        private void StartPlayniteProcess(string exeName, string arguments = "")
        {
            string exePath = Path.Combine(PlayniteApi.Paths.ApplicationPath, exeName);
            _fileLogger?.Info($"Launching: {exePath} {arguments}");

            if (!File.Exists(exePath))
            {
                _fileLogger?.Error($"Playnite executable not found: {exePath}");
                return;
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments,
                    UseShellExecute = false,
                    WorkingDirectory = PlayniteApi.Paths.ApplicationPath
                });
            }
            catch (Exception ex)
            {
                // e.g. SmartScreen/AV blocking the launch - don't let it bubble into Playnite's event loop
                _fileLogger?.Error($"Failed to launch {exeName}: {ex.Message}");
                Logger.Error(ex, $"ControlUp: Failed to launch {exeName}");
            }
        }

        public void OnSettingsChanged()
        {
            var currentMode = PlayniteApi.ApplicationInfo.Mode;
            if (currentMode == ApplicationMode.Fullscreen)
            {
                _fileLogger?.Info("Settings changed but in fullscreen mode, ignoring");
                return;
            }

            var newTriggerMode = Settings.Settings.FullscreenTriggerMode;
            var newEnableHotkey = Settings.Settings.EnableHotkey;

            bool modeChanged = newTriggerMode != _lastTriggerMode;
            bool hotkeyChanged = newEnableHotkey != _lastEnableHotkey;

            if (!modeChanged && !hotkeyChanged)
            {
                _fileLogger?.Info("Settings changed but trigger mode and hotkey unchanged");
                return;
            }

            _fileLogger?.Info($"Settings changed: TriggerMode {_lastTriggerMode} -> {newTriggerMode}, Hotkey {_lastEnableHotkey} -> {newEnableHotkey}");

            // Reset state using SDK API
            var connectedControllers = PlayniteApi.GetConnectedControllers();
            _controllerWasConnected = (connectedControllers != null && connectedControllers.Count > 0) ||
                                      HidControllerDetector.IsAnyControllerConnected();
            _pressedButtons.Clear();
            _hotkeyTriggered = false;

            _lastTriggerMode = newTriggerMode;
            _lastEnableHotkey = newEnableHotkey;
        }
    }
}
