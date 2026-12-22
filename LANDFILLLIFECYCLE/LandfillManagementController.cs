namespace LANDFILLLIFECYCLE
{
    /// <summary>
    /// Landfill Lifecycle Management Controller
    ///
    /// Version 5.2
    ///
    /// Maintains the logical state of the future
    /// Landfill Lifecycle management window.
    ///
    /// Supported operations:
    /// - Open
    /// - Close
    /// - Toggle
    /// - Minimize
    /// - Restore
    /// - Reset
    ///
    /// No graphical window is rendered yet.
    ///
    /// This class does not access ECS entities,
    /// modify landfill data, or affect save files.
    /// </summary>
    public static class LandfillManagementController
    {
        // -----------------------------------------
        // INTERNAL STATE
        // -----------------------------------------

        private static bool s_IsOpen = false;
        private static int s_TabRequest;
        internal static string TabShortcut { get; set; } = "";
        internal static uint OpenRevision { get; private set; }

        internal static void OpenTab(string tab)
        {
            OpenWindow();
            TabShortcut = $"{++s_TabRequest}|{tab}";
        }

        private static bool s_IsMinimized = false;

        // -----------------------------------------
        // PUBLIC STATE
        // -----------------------------------------

        public static bool IsOpen
        {
            get
            {
                return s_IsOpen;
            }
        }

        public static bool IsMinimized
        {
            get
            {
                return s_IsMinimized;
            }
        }

        // -----------------------------------------
        // TOGGLE WINDOW
        // -----------------------------------------

        public static void ToggleWindow()
        {
            if (s_IsOpen)
            {
                CloseWindow();
            }
            else
            {
                OpenWindow();
            }
        }

        // -----------------------------------------
        // OPEN WINDOW
        // -----------------------------------------

        public static void OpenWindow()
        {
            OpenRevision++;
            s_IsOpen = true;

            s_IsMinimized = false;

            Mod.log.Info(
                "MANAGEMENT: Window state OPEN."
            );
        }

        // -----------------------------------------
        // CLOSE WINDOW
        // -----------------------------------------

        public static void CloseWindow()
        {
            s_IsOpen = false;

            s_IsMinimized = false;

            Mod.log.Info(
                "MANAGEMENT: Window state CLOSED."
            );
        }

        // -----------------------------------------
        // MINIMIZE WINDOW
        // -----------------------------------------

        public static void MinimizeWindow()
        {
            if (!s_IsOpen)
            {
                return;
            }

            s_IsMinimized = true;

            Mod.log.Info(
                "MANAGEMENT: Window state MINIMIZED."
            );
        }

        // -----------------------------------------
        // RESTORE WINDOW
        // -----------------------------------------

        public static void RestoreWindow()
        {
            if (!s_IsOpen)
            {
                return;
            }

            OpenRevision++;
            s_IsMinimized = false;

            Mod.log.Info(
                "MANAGEMENT: Window state RESTORED."
            );
        }

        // -----------------------------------------
        // RESET CONTROLLER
        // -----------------------------------------

        public static void Reset()
        {
            s_IsOpen = false;
            s_IsMinimized = false;
            TabShortcut = "";

            Mod.log.Info(
                "MANAGEMENT: Controller state reset."
            );
        }
    }
}
