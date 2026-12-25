using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using MusicBeePlugin.Host;
using MusicBeePlugin.Settings;
using FfiGen = MusicBeePlugin.Ffi.Generated;

namespace MusicBeePlugin
{
    /// <summary>
    ///     The MusicBee Plugin class. Used to communicate with the MusicBee API.
    /// </summary>
#pragma warning disable CA1001 // Types that own disposable fields should be disposable
    public partial class Plugin
#pragma warning restore CA1001 // Types that own disposable fields should be disposable
    {
        private readonly PluginInfo _about = new PluginInfo();

        /// <summary>
        ///     The mb api interface.
        /// </summary>
        private MusicBeeApiInterface _api;

        /// <summary>
        ///     The hand-wired composition root (providers + services + FFI bridge).
        /// </summary>
        private PluginHost _host;

        /// <summary>The preferences panel, built lazily in <see cref="Configure" />.</summary>
        private ConfigurationPanel _configPanel;

        /// <summary>
        ///     The Tools menu item registered with MusicBee. Keeping the returned
        ///     item also makes the registration explicit and lets a later plugin
        ///     lifecycle clean-up detach it safely if MusicBee asks us to close.
        /// </summary>
        private ToolStripItem _toolsMenuItem;

        /// <summary>Plugin version string, shown in the preferences panel.</summary>
        private string _version;

        /// <summary>
        ///     Return the product's semantic version, including a prerelease suffix
        ///     when present, without SDK-added build metadata.
        /// </summary>
        private static string ProductVersion(Version assemblyVersion)
        {
            try
            {
                var informational = Assembly
                    .GetExecutingAssembly()
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion;

                if (!string.IsNullOrWhiteSpace(informational))
                {
                    var plus = informational.IndexOf('+');
                    return plus >= 0 ? informational.Substring(0, plus) : informational;
                }
            }
            catch (Exception)
            {
                // Fall back to AssemblyVersion so a metadata read failure cannot
                // prevent MusicBee from loading the plugin.
            }

            return assemblyVersion.ToString();
        }

        /// <summary>
        ///     This function initialized the Plugin.
        /// </summary>
        /// <param name="apiInterfacePtr"></param>
        /// <returns></returns>
        public PluginInfo Initialise(IntPtr apiInterfacePtr)
        {
            // MusicBee calls this directly; an exception escaping here would take
            // the host down. The whole body is guarded so a failure leaves the
            // plugin degraded (remote off) but MusicBee running, returning the
            // (field-initialized) _about either way.
            try
            {
                _api = new MusicBeeApiInterface();
                _api.Initialise(apiInterfacePtr);

                var version = Assembly.GetExecutingAssembly().GetName().Version;
                _version = ProductVersion(version);

                _about.PluginInfoVersion = PluginInfoVersion;
                _about.Name = "StreamBee Plugin";
                _about.Description = "MusicBee remote control and on-device playback bridge for StreamBee.";
                _about.Author = "Konstantinos Paparas (aka Kelsos)";
                _about.TargetApplication = "StreamBee";
                _about.Type = PluginType.General;
                _about.VersionMajor = Convert.ToInt16(version.Major);
                _about.VersionMinor = Convert.ToInt16(version.Minor);
                _about.Revision = Convert.ToInt16(version.Build);
                _about.MinInterfaceVersion = MinInterfaceVersion;
                _about.MinApiRevision = MinApiRevision;
                // PlayerEvents drives the now-playing/transport broadcasts; TagEvents
                // delivers the library-change notifications the Scanner reacts to
                // (FileAddedToLibrary, TagsChanged, FileDeleted, LibrarySwitched) so a
                // tag/artwork edit refreshes the metadata + cover caches without a
                // restart. Unhandled types are ignored in ReceiveNotification.
                _about.ReceiveNotifications =
                    ReceiveNotificationFlags.PlayerEvents | ReceiveNotificationFlags.TagEvents;
                // Non-zero height tells MusicBee this plugin has a preferences panel;
                // MusicBee then calls Configure(panelHandle) to populate it. The panel
                // now holds only a Configure button, so it needs little room.
                _about.ConfigurationPanelHeight = 48;

                if (_api.ApiRevision < MinApiRevision)
                    return _about;

                // Register this before booting the Rust host. MusicBee expects menu
                // items to be added during Initialise; doing it first means a slow
                // or degraded core startup cannot prevent the entry from appearing.
                RegisterToolsMenu();
                InitializeHost(_version, apiInterfacePtr);
            }
            catch (Exception ex)
            {
                LogToFallback("FATAL: Plugin Initialise failed", ex);
            }

            return _about;
        }

        /// <summary>
        ///     Adds the StreamBee settings command to MusicBee's Tools menu.
        ///     MusicBee invokes plugin initialisation on its UI thread, so keep this
        ///     call synchronous and retain the returned item for the plugin lifetime.
        /// </summary>
        private void RegisterToolsMenu()
        {
            if (_toolsMenuItem != null)
                return;

            try
            {
                _toolsMenuItem = _api.MB_AddMenuItem(
                    "mnuTools/StreamBee",
                    "StreamBee: open settings",
                    (sender, args) => OpenSettingsDialog());
            }
            catch (Exception ex)
            {
                LogToFallback("Tools menu registration failed", ex);
            }
        }

        /// <summary>
        ///     Open the settings dialog (shared by the Configure button and the
        ///     Tools menu entry). No-op if the host failed to start.
        /// </summary>
        private void OpenSettingsDialog()
        {
            if (_host == null)
                return;

            // Invoked by MusicBee (Tools-menu callback) and by the Configure
            // button; guard so a dialog-construction failure never escapes to the
            // host.
            try
            {
                using (var dialog = new SettingsDialog(_host, _version))
                    dialog.ShowDialog();
            }
            catch (Exception ex)
            {
                LogToFallback("Settings dialog failed", ex);
            }
        }

        /// <summary>
        ///     Builds the composition root and boots the Rust core. Wrapped in a
        ///     catch-all so a startup failure leaves the plugin degraded (remote
        ///     off) rather than crashing MusicBee.
        /// </summary>
        /// <param name="version">The plugin's semantic product version.</param>
        /// <param name="apiInterfacePtr">MusicBee's native API interface pointer.</param>
        private void InitializeHost(string version, IntPtr apiInterfacePtr)
        {
            try
            {
                _host = new PluginHost(
                    _api,
                    apiInterfacePtr,
                    _api.Setting_GetPersistentStoragePath(),
                    version);
                _host.Start();
            }
            catch (Exception ex)
            {
                // Log the error to a fallback location and ensure the plugin
                // never crashes MusicBee.
                LogToFallback("FATAL: Plugin initialization failed", ex);

                // Ensure _host is null so other methods handle it gracefully.
                _host = null;
            }
        }

        /// <summary>
        ///     Best-effort error log to a fallback file, used by the MusicBee-facing
        ///     entry points so a failure is recorded but never propagates into the
        ///     host. Swallows its own errors (including a missing/failed API).
        /// </summary>
        private void LogToFallback(string context, Exception ex)
        {
            try
            {
                var fallbackPath = Path.Combine(
                    _api.Setting_GetPersistentStoragePath(),
                    "mb_remote",
                    "initialization_error.log");
                Directory.CreateDirectory(Path.GetDirectoryName(fallbackPath));
                File.AppendAllText(fallbackPath,
                    $"[{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.ffffffZ}] {context}: {ex}\n");
            }
            catch
            {
                // If logging fails, continue silently to prevent MusicBee crash.
            }
        }

        /// <summary>
        ///     Creates the MusicBee plugin Configuration panel.
        /// </summary>
        /// <param name="panelHandle">
        ///     The panel handle.
        /// </param>
        /// <returns>
        ///     The <see cref="bool" />.
        /// </returns>
        public bool Configure(IntPtr panelHandle)
        {
            // The core owns settings; the panel reads/writes them over the FFI.
            if (_host == null || panelHandle == IntPtr.Zero)
                return false;

            // MusicBee calls this directly; guard so a panel-construction failure
            // returns false instead of propagating into the host.
            try
            {
                var panel = Control.FromHandle(panelHandle);
                if (panel == null)
                    return false;

                _configPanel = new ConfigurationPanel(_host, _version);
                _configPanel.AttachTo(panel);
                return true;
            }
            catch (Exception ex)
            {
                LogToFallback("Configure panel failed", ex);
                return false;
            }
        }

        /// <summary>
        ///     Called when MusicBee closes or the plugin is disabled.
        /// </summary>
        /// <param name="reason">The reason for closing.</param>
        public void Close(PluginCloseReason reason)
        {
            _host?.Dispose();
            _host = null;
            _toolsMenuItem = null;
        }

        /// <summary>
        ///     Cleans up any persisted files during the plugin uninstall.
        /// </summary>
        public void Uninstall()
        {
            try
            {
                var settingsFolder = Path.Combine(
                    _api.Setting_GetPersistentStoragePath(),
                    "mb_remote");
                if (Directory.Exists(settingsFolder))
                    Directory.Delete(settingsFolder, true);
            }
            catch
            {
                // Best-effort cleanup; never throw out of Uninstall.
            }
        }

        /// <summary>
        ///     Called by MusicBee when the user clicks Save/Apply in the Preferences
        ///     screen. The embedded panel holds only a Configure button now; settings
        ///     are edited and persisted in the settings dialog, so there is nothing to
        ///     apply here.
        /// </summary>
        public void SaveSettings()
        {
        }

        /// <summary>
        ///     Receives event Notifications from MusicBee. It is only required if the about.ReceiveNotificationFlags =
        ///     PlayerEvents.
        /// </summary>
        /// <param name="sourceFileUrl"></param>
        /// <param name="type"></param>
        public void ReceiveNotification(string sourceFileUrl, NotificationType type)
        {
            if (_host == null)
                return;

            // Map MusicBee's notification to the core's NotificationType (the
            // generated FFI enum). Only the events the core re-queries are
            // forwarded; anything else is ignored.
            FfiGen.NotificationType coreType;
            switch (type)
            {
                case NotificationType.TrackChanged:
                    coreType = FfiGen.NotificationType.TrackChanged;
                    break;
                case NotificationType.PlayStateChanged:
                    coreType = FfiGen.NotificationType.PlayStateChanged;
                    break;
                case NotificationType.VolumeLevelChanged:
                    coreType = FfiGen.NotificationType.VolumeLevelChanged;
                    break;
                case NotificationType.VolumeMuteChanged:
                    coreType = FfiGen.NotificationType.VolumeMuteChanged;
                    break;
                case NotificationType.NowPlayingLyricsReady:
                    coreType = FfiGen.NotificationType.NowPlayingLyricsReady;
                    break;
                case NotificationType.NowPlayingArtworkReady:
                    coreType = FfiGen.NotificationType.NowPlayingArtworkReady;
                    break;
                case NotificationType.PlayingTracksChanged:
                    coreType = FfiGen.NotificationType.NowPlayingListChanged;
                    break;
                case NotificationType.FileAddedToLibrary:
                case NotificationType.FileDeleted:
                    _host.LibraryChanged();
                    coreType = FfiGen.NotificationType.FileAddedToLibrary;
                    _host.RefreshStreamLibrary();
                    break;
                // Tag edits (artwork included) change cached metadata but do not
                // change whether a path is allowed by the stream server.
                case NotificationType.TagsChanged:
                    _host.LibraryChanged();
                    coreType = FfiGen.NotificationType.FileAddedToLibrary;
                    break;
                case NotificationType.LibrarySwitched:
                    _host.LibraryChanged();
                    coreType = FfiGen.NotificationType.LibrarySwitched;
                    _host.RefreshStreamLibrary();
                    break;
                case NotificationType.PlaylistCreated:
                case NotificationType.PlaylistUpdated:
                case NotificationType.PlaylistDeleted:
                    _host.LibraryChanged(true);
                    _host.RefreshStreamLibrary();
                    return;
                default:
                    return;
            }

            _host.HandleNotification((int)coreType);
        }
    }
}
