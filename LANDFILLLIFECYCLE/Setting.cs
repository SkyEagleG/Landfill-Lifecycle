using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Input;
using Game.Modding;
using Game.Settings;
using Game.UI;
using System.Collections.Generic;

namespace LANDFILLLIFECYCLE
{
    public enum LandfillLauncherPlacement { Right, UnifiedMenu, Both, None }
    public enum LandfillTopLaunchers { Neither, TopToolbar, UnifiedMenu, Both }
    public enum LifecycleInputLevel { None, Financial, Low, Balanced, Realistic }
    public enum LifecycleTimeLevel { NearlyInstant, Balanced, Realistic }

    [FileLocation(nameof(LANDFILLLIFECYCLE))]
    [SettingsUIGroupOrder(kGeneralGroup, kInterfaceGroup, kMessagesGroup, kDiagnosticsGroup, kKeybindingGroup)]
    [SettingsUIShowGroupName(kGeneralGroup, kInterfaceGroup, kMessagesGroup, kDiagnosticsGroup, kKeybindingGroup)]
    [SettingsUIKeyboardAction(
        Mod.kButtonActionName,
        ActionType.Button,
        usages: new string[] { Usages.kMenuUsage, "TestUsage" },
        interactions: new string[] { "UIButton" }
    )]
    [SettingsUIKeyboardAction(
        Mod.kManagementActionName,
        ActionType.Button,
        usages: new string[] { Usages.kMenuUsage, "TestUsage" },
        interactions: new string[] { "UIButton" }
    )]
    [SettingsUIKeyboardAction(Mod.kOverviewActionName, ActionType.Button, usages: new string[] { Usages.kMenuUsage }, interactions: new string[] { "UIButton" })]
    [SettingsUIKeyboardAction(Mod.kRegistryActionName, ActionType.Button, usages: new string[] { Usages.kMenuUsage }, interactions: new string[] { "UIButton" })]
    [SettingsUIKeyboardAction(Mod.kSelectedActionName, ActionType.Button, usages: new string[] { Usages.kMenuUsage }, interactions: new string[] { "UIButton" })]
    [SettingsUIKeyboardAction(Mod.kPlanningActionName, ActionType.Button, usages: new string[] { Usages.kMenuUsage }, interactions: new string[] { "UIButton" })]
    [SettingsUIKeyboardAction(Mod.kNotificationsActionName, ActionType.Button, usages: new string[] { Usages.kMenuUsage }, interactions: new string[] { "UIButton" })]
    [SettingsUIKeyboardAction(Mod.kPreCappingActionName, ActionType.Button, usages: new string[] { Usages.kMenuUsage }, interactions: new string[] { "UIButton" })]
    [SettingsUIKeyboardAction(Mod.kCappingActionName, ActionType.Button, usages: new string[] { Usages.kMenuUsage }, interactions: new string[] { "UIButton" })]
    [SettingsUIKeyboardAction(Mod.kPostClosureActionName, ActionType.Button, usages: new string[] { Usages.kMenuUsage }, interactions: new string[] { "UIButton" })]
    [SettingsUIKeyboardAction(Mod.kConversionActionName, ActionType.Button, usages: new string[] { Usages.kMenuUsage }, interactions: new string[] { "UIButton" })]
    public class Setting : ModSetting
    {
        public const string kSection = "General";
        public const string kDiagnosticsSection = "DiagnosticDevelopment";
        public const string kGeneralGroup = "General";
        public const string kKeybindingsSection = "Shortcuts";
        public const string kMessagesGroup = "Messages";
        public const string kDiagnosticsGroup = "Diagnostics";
        public const string kInterfaceGroup = "Interface";
        public const string kKeybindingGroup = "KeyBinding";

        public Setting(IMod mod) : base(mod)
        {
            SetDefaults();
        }

        [SettingsUISection(kSection, kGeneralGroup)]
        public LifecycleInputLevel RequiredInputs { get; set; }

        [SettingsUISection(kSection, kGeneralGroup)]
        public LifecycleTimeLevel RequiredTime { get; set; }

        [SettingsUISection(kSection, kGeneralGroup)]
        [SettingsUIDisableByCondition(typeof(Setting), nameof(DeveloperTimeUnavailable))]
        public bool DeveloperTime { get; set; }

        public bool DevelopmentUnavailable() => !EnableLandfillMaintenance;
        public bool DeveloperTimeUnavailable() => DevelopmentUnavailable() || !ShowDevelopmentTab;
        internal static bool FastWork => Mod.CurrentSettings is Setting settings &&
            settings.DeveloperTime && !settings.DeveloperTimeUnavailable();

        [SettingsUISection(kSection, kGeneralGroup)]
        public bool AllowLandfillRegrading { get; set; }

        [SettingsUISection(kSection, kMessagesGroup)]
        public bool MuteFullNotices { get; set; }

        [SettingsUISection(kSection, kMessagesGroup)]
        public bool MuteCappingNotices { get; set; }

        [SettingsUISection(kSection, kMessagesGroup)]
        public bool MuteConversionNotices { get; set; }

        [SettingsUISection(kSection, kMessagesGroup)]
        public bool MuteDeliveryWarnings { get; set; }

        [SettingsUISection(kSection, kMessagesGroup)]
        public bool MuteRedesignNotices { get; set; }

        [SettingsUISection(kSection, kMessagesGroup)]
        public bool MuteDemolitionNotices { get; set; }

        [SettingsUISection(kSection, kMessagesGroup)]
        public bool MuteResetNotices { get; set; }

        [SettingsUISection(kDiagnosticsSection, kDiagnosticsGroup)]
        public bool EnableLandfillMaintenance { get; set; }

        [SettingsUISection(kDiagnosticsSection, kDiagnosticsGroup)]
        public bool DetailedLogging { get; set; }

        [SettingsUISection(kDiagnosticsSection, kDiagnosticsGroup)]
        public bool RemoveMissingLandfillPlaceholders { get; set; }

        // Interface settings affect visibility only; they do not change landfills.
        private LandfillLauncherPlacement? m_LauncherPlacement;

        [SettingsUIHidden]
        public bool ShowManagementLauncher { get; set; }

        [SettingsUIHidden]
        public LandfillLauncherPlacement LauncherPlacement
        {
            get => m_LauncherPlacement ?? (ShowManagementLauncher ? LandfillLauncherPlacement.Right : LandfillLauncherPlacement.None);
            set
            {
                m_LauncherPlacement = value;
                ShowManagementLauncher = value != LandfillLauncherPlacement.None;
            }
        }

        private LandfillTopLaunchers? m_TopLaunchers;
        private bool? m_RightLauncher;

        [SettingsUISection(kSection, kInterfaceGroup)]
        public LandfillTopLaunchers TopLaunchers
        {
            get => m_TopLaunchers ?? (LauncherPlacement == LandfillLauncherPlacement.UnifiedMenu ||
                LauncherPlacement == LandfillLauncherPlacement.Both ? LandfillTopLaunchers.UnifiedMenu : LandfillTopLaunchers.Neither);
            set => m_TopLaunchers = value;
        }

        [SettingsUISection(kSection, kInterfaceGroup)]
        public bool RightLauncher
        {
            get => m_RightLauncher ?? (LauncherPlacement == LandfillLauncherPlacement.Right ||
                LauncherPlacement == LandfillLauncherPlacement.Both);
            set => m_RightLauncher = value;
        }

        [SettingsUISection(kDiagnosticsSection, kDiagnosticsGroup)]
        [SettingsUIDisableByCondition(typeof(Setting), nameof(DevelopmentUnavailable))]
        public bool ShowDevelopmentTab
        {
            get => EnableLandfillMaintenance && m_ShowDevelopment;
            set => m_ShowDevelopment = value;
        }
        private bool m_ShowDevelopment;

        [SettingsUISection(kSection, kInterfaceGroup)]
        public bool ShowSelectedLandfillCard { get; set; }

        [SettingsUISection(kSection, kInterfaceGroup)]
        public bool CompactManagementWindow { get; set; }

        [SettingsUISection(kSection, kInterfaceGroup)]
        public bool ReturnToSelectionToolOnOpen { get; set; }

        [SettingsUISection(kSection, kInterfaceGroup)]
        public bool ShowLandfillRegistry { get; set; }

        [SettingsUISection(kDiagnosticsSection, kDiagnosticsGroup)]
        public bool EnableDevelopmentStateReset { get; set; }

        [SettingsUISection(kDiagnosticsSection, kDiagnosticsGroup)]
        public bool EnablePhysicalCapDepth { get; set; }

        // Off by default: affects vanilla garbage availability on TEST SAVES only.
        [SettingsUISection(kDiagnosticsSection, kDiagnosticsGroup)]
        public bool EnableExperimentalGarbageSuppression { get; set; }

        [SettingsUIKeyboardBinding(
            BindingKeyboard.C,
            Mod.kButtonActionName,
            shift: true
        )]
        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        public ProxyBinding CapLandfillBinding { get; set; }

        [SettingsUIKeyboardBinding(
            BindingKeyboard.C,
            Mod.kManagementActionName,
            alt: true
        )]
        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        public ProxyBinding ManagementWindowBinding { get; set; }

        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        [SettingsUIKeyboardBinding(Mod.kOverviewActionName)]
        public ProxyBinding OverviewTabBinding { get; set; }

        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        [SettingsUIKeyboardBinding(Mod.kRegistryActionName)]
        public ProxyBinding RegistryTabBinding { get; set; }

        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        [SettingsUIKeyboardBinding(Mod.kSelectedActionName)]
        public ProxyBinding SelectedTabBinding { get; set; }

        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        [SettingsUIKeyboardBinding(Mod.kPlanningActionName)]
        public ProxyBinding PlanningTabBinding { get; set; }

        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        [SettingsUIKeyboardBinding(Mod.kNotificationsActionName)]
        public ProxyBinding NotificationsTabBinding { get; set; }

        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        [SettingsUIKeyboardBinding(Mod.kPreCappingActionName)]
        public ProxyBinding PreCappingTabBinding { get; set; }

        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        [SettingsUIKeyboardBinding(Mod.kCappingActionName)]
        public ProxyBinding CappingTabBinding { get; set; }

        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        [SettingsUIKeyboardBinding(Mod.kPostClosureActionName)]
        public ProxyBinding PostClosureTabBinding { get; set; }

        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        [SettingsUIKeyboardBinding(Mod.kConversionActionName)]
        public ProxyBinding ConversionTabBinding { get; set; }

        [SettingsUISection(kKeybindingsSection, kKeybindingGroup)]
        public bool ResetBindings
        {
            set
            {
                Mod.log.Info("Landfill Lifecycle: Reset keybindings requested.");
                ResetKeyBindings();
            }
        }

        internal bool IsNoticeMuted(LandfillNotice notice) => notice switch
        {
            LandfillNotice.Full => MuteFullNotices,
            LandfillNotice.PreCappingStarted or LandfillNotice.PreCappingComplete or LandfillNotice.CappingComplete or
                LandfillNotice.PropReviewTimedOut or LandfillNotice.PropReviewOpened or LandfillNotice.PropReviewClosingSoon or
                LandfillNotice.PropReviewTimedOutKeeping or LandfillNotice.PropReviewTimedOutRemoving => MuteCappingNotices,
            LandfillNotice.PreConversionStarted or LandfillNotice.ConversionStarted or LandfillNotice.ConversionComplete => MuteConversionNotices,
            LandfillNotice.DeliveryBlocked => MuteDeliveryWarnings,
            LandfillNotice.RedesignStarted or LandfillNotice.RedesignComplete => MuteRedesignNotices,
            LandfillNotice.RezoningRequested or LandfillNotice.DemolitionStarted or LandfillNotice.DemolitionComplete or LandfillNotice.DemolitionAborted
                => MuteDemolitionNotices,
            LandfillNotice.ResetToClosed => MuteResetNotices,
            _ => false
        };

        public override void SetDefaults()
        {
            RequiredInputs = LifecycleInputLevel.Balanced;
            RequiredTime = LifecycleTimeLevel.NearlyInstant;
            DeveloperTime = false;
            MuteFullNotices = false;
            MuteCappingNotices = false;
            MuteConversionNotices = false;
            MuteDeliveryWarnings = false;
            MuteRedesignNotices = false;
            MuteDemolitionNotices = false;
            MuteResetNotices = false;
            AllowLandfillRegrading = false;
            EnableLandfillMaintenance = false;
            DetailedLogging = true;
            RemoveMissingLandfillPlaceholders = false;
            m_LauncherPlacement = null;
            m_TopLaunchers = null;
            m_RightLauncher = null;
            ShowManagementLauncher = true;
            ShowDevelopmentTab = false;
            ShowSelectedLandfillCard = true;
            CompactManagementWindow = false;
            ReturnToSelectionToolOnOpen = true;
            ShowLandfillRegistry = true;
            EnableDevelopmentStateReset = true;
            EnableExperimentalGarbageSuppression = false;
        }
    }

    public class LocaleEN : IDictionarySource
    {
        private readonly Setting m_Setting;

        public LocaleEN(Setting setting)
        {
            m_Setting = setting;
        }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(
            IList<IDictionaryEntryError> errors,
            Dictionary<string, int> indexCounts
        )
        {
            var entries = new Dictionary<string, string>
            {
                { m_Setting.GetSettingsLocaleID(), $"Landfill Lifecycle · {Mod.ReleaseLabel}" },
                { m_Setting.GetOptionTabLocaleID(Setting.kSection), "General" },
                { m_Setting.GetOptionTabLocaleID(Setting.kDiagnosticsSection), "Diagnostic / Development" },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.RequiredInputs)), "Required inputs" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.RequiredInputs)),
                    "Choose the input rules for new capping and conversion work. None is unrealistic and not suggested. Financial charges the city a one-time fee instead of requiring deliveries. Material deliveries are simulated." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.RequiredTime)), "Required time" },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.DeveloperTime)), "Developer time" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.DeveloperTime)),
                    "Enable Maintenance and Development first. New grading and Capping timers take two simulated seconds each at any speed setting. Terrain checks and active tools can still delay work." },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.RequiredTime)),
                    "Quicker gives the shortest work times. Balanced takes 3 times as long and Realistic takes 10 times as long." },
                { m_Setting.GetEnumValueLocaleID(LifecycleInputLevel.None), "None (unrealistic, not suggested)" },
                { m_Setting.GetEnumValueLocaleID(LifecycleInputLevel.Financial), "Financial (money only)" },
                { m_Setting.GetEnumValueLocaleID(LifecycleInputLevel.Low), "Low" },
                { m_Setting.GetEnumValueLocaleID(LifecycleInputLevel.Balanced), "Balanced" },
                { m_Setting.GetEnumValueLocaleID(LifecycleInputLevel.Realistic), "Realistic" },
                { m_Setting.GetEnumValueLocaleID(LifecycleTimeLevel.NearlyInstant), "Quicker" },
                { m_Setting.GetEnumValueLocaleID(LifecycleTimeLevel.Balanced), "Balanced" },
                { m_Setting.GetEnumValueLocaleID(LifecycleTimeLevel.Realistic), "Realistic" },
                { m_Setting.GetOptionGroupLocaleID(Setting.kGeneralGroup), "Capping Input Requirements" },
                { m_Setting.GetOptionTabLocaleID(Setting.kKeybindingsSection), "Keybindings" },
                { m_Setting.GetOptionGroupLocaleID(Setting.kMessagesGroup), "Messages" },
                { m_Setting.GetOptionGroupLocaleID(Setting.kDiagnosticsGroup), "Diagnostics" },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.EnableLandfillMaintenance)), "Enable Maintenance tab" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.EnableLandfillMaintenance)),
                    "Show Maintenance with Utilities first, followed by Integrity and Mod removal. Utilities includes manual fill and hold. Enable Development separately." },
                { m_Setting.GetOptionGroupLocaleID(Setting.kInterfaceGroup), "Interface" },
                { m_Setting.GetOptionGroupLocaleID(Setting.kKeybindingGroup), "Keybindings" },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.MuteFullNotices)), "Mute Full notices" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.MuteFullNotices)), "Suppress new notices when a landfill reaches capacity." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.MuteCappingNotices)), "Mute capping notices" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.MuteCappingNotices)), "Suppress notices for Pre-capping and completed capping." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.MuteConversionNotices)), "Mute conversion notices" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.MuteConversionNotices)), "Suppress notices for conversion preparation, startup, and completion." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.MuteDeliveryWarnings)), "Mute delivery warnings" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.MuteDeliveryWarnings)), "Suppress notices about blocked material deliveries." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.MuteRedesignNotices)), "Mute redevelopment notices" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.MuteRedesignNotices)), "Suppress redesign start and completion notices." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.MuteDemolitionNotices)), "Mute rezoning and demolition notices" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.MuteDemolitionNotices)), "Suppress approval, demolition, and demolition cancellation notices." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.MuteResetNotices)), "Mute Closed reset notices" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.MuteResetNotices)), "Suppress notices when a conversion returns to Closed." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.AllowLandfillRegrading)), "Allow regrading" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.AllowLandfillRegrading)), "Show Reset grade design in Pre-capping. This highly unrealistic option turns off after a successful reset. Council approval uses Required time. Removing the cap and restoring the grade cannot be undone." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.DetailedLogging)),
                    "Detailed diagnostic logging" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.DetailedLogging)),
                    "Enable additional diagnostic messages in features that support this setting. " +
                    "Core V5 diagnostic messages are still always logged." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.RemoveMissingLandfillPlaceholders)),
                    "Remove missing landfill placeholders" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.RemoveMissingLandfillPlaceholders)),
                    "Automatically clear missing static props owned by capped vanilla landfill lots. With this off, new capping jobs ask what to do. " +
                    "A decision for an individual landfill takes priority over this setting." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.TopLaunchers)), "Top toolbar and Universal Mod Menu" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.TopLaunchers)),
                    "Choose a launcher in the top-left toolbar, the game's Universal Mod Menu, both, or neither." },
                { m_Setting.GetEnumValueLocaleID(LandfillTopLaunchers.Neither), "Neither" },
                { m_Setting.GetEnumValueLocaleID(LandfillTopLaunchers.TopToolbar), "Top toolbar" },
                { m_Setting.GetEnumValueLocaleID(LandfillTopLaunchers.UnifiedMenu), "Universal Mod Menu" },
                { m_Setting.GetEnumValueLocaleID(LandfillTopLaunchers.Both), "Both" },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.RightLauncher)), "Right-side launcher" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.RightLauncher)), "Show a separate launcher beside Chirper." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ShowDevelopmentTab)), "Enable Development tab" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.ShowDevelopmentTab)),
                    "Show the Development subtab in Maintenance. Use these experimental tools on disposable test saves." },
                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ReturnToSelectionToolOnOpen)),
                    "Return to selection tool when Management opens" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.ReturnToSelectionToolOnOpen)),
                    "Switch away from an idle editing tool when opening or restoring the landfill window, or when starting a Development reset. Active edits and previews are preserved." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ShowSelectedLandfillCard)),
                    "Show selected-landfill card" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.ShowSelectedLandfillCard)),
                    "Show the temporary floating status card when a landfill is selected. " +
                    "This does not affect the game's normal building information panel." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.CompactManagementWindow)),
                    "Use reduced-size panel" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.CompactManagementWindow)),
                    "Use the narrower management panel. Full Size Panel is the default." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ShowLandfillRegistry)),
                    "Show landfill registry" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.ShowLandfillRegistry)),
                    "Show collapsible landfill entries in the management window (up to 24 shown)." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.EnableDevelopmentStateReset)),
                    "Enable development state reset" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.EnableDevelopmentStateReset)),
                    "Allow experimental lifecycle states to be reset to Operating. " +
                    "For early access testing. This option does not modify garbage operations." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.EnablePhysicalCapDepth)),
                    "Build physical cap thickness" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.EnablePhysicalCapDepth)),
                    "Preview option. New capping projects add each cover layer's thickness to the approved footprint." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.EnableExperimentalGarbageSuppression)),
                    "EXPERIMENTAL: Suppress landfill garbage availability" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.EnableExperimentalGarbageSuppression)),
                    "TEST SAVES ONLY. When enabled, tries to suppress new garbage acceptance " +
                    "and dispatch availability for capping/closed landfills. This is not a " +
                    "complete closure: existing trucks, requests, and processing remain. " +
                    "The vanilla garbage AI may overwrite these values." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.CapLandfillBinding)),
                    "Begin Pre-capping" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.CapLandfillBinding)),
                    "Begin staged capping for the selected full landfill." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ManagementWindowBinding)),
                    "Open Landfill Management" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.ManagementWindowBinding)),
                    "Open or close the Landfill Lifecycle management window." },

                { m_Setting.GetOptionLabelLocaleID(nameof(Setting.ResetBindings)),
                    "Reset keybindings" },
                { m_Setting.GetOptionDescLocaleID(nameof(Setting.ResetBindings)),
                    "Restore the default Landfill Lifecycle keyboard shortcuts." },

                { m_Setting.GetBindingKeyLocaleID(Mod.kButtonActionName),
                    "Begin Pre-capping" },
                { m_Setting.GetBindingKeyLocaleID(Mod.kManagementActionName),
                    "Open Landfill Management" },
                { m_Setting.GetBindingMapLocaleID(),
                    "Landfill Lifecycle Controls" }
            };
            entries[m_Setting.GetOptionLabelLocaleID(nameof(Setting.OverviewTabBinding))] = "Open Overview";
            entries[m_Setting.GetOptionDescLocaleID(nameof(Setting.OverviewTabBinding))] = "Open the Overview tab when available.";
            entries[m_Setting.GetBindingKeyLocaleID(Mod.kOverviewActionName)] = "Open Overview";
            entries[m_Setting.GetOptionLabelLocaleID(nameof(Setting.RegistryTabBinding))] = "Open Landfills";
            entries[m_Setting.GetOptionDescLocaleID(nameof(Setting.RegistryTabBinding))] = "Open the Landfills tab when available.";
            entries[m_Setting.GetBindingKeyLocaleID(Mod.kRegistryActionName)] = "Open Landfills";
            entries[m_Setting.GetOptionLabelLocaleID(nameof(Setting.SelectedTabBinding))] = "Open Management";
            entries[m_Setting.GetOptionDescLocaleID(nameof(Setting.SelectedTabBinding))] = "Open the Management tab when available.";
            entries[m_Setting.GetBindingKeyLocaleID(Mod.kSelectedActionName)] = "Open Management";
            entries[m_Setting.GetOptionLabelLocaleID(nameof(Setting.PlanningTabBinding))] = "Open Landfill Planning";
            entries[m_Setting.GetOptionDescLocaleID(nameof(Setting.PlanningTabBinding))] = "Open the Landfill Planning tab when available.";
            entries[m_Setting.GetBindingKeyLocaleID(Mod.kPlanningActionName)] = "Open Landfill Planning";
            entries[m_Setting.GetOptionLabelLocaleID(nameof(Setting.NotificationsTabBinding))] = "Open Notifications";
            entries[m_Setting.GetOptionDescLocaleID(nameof(Setting.NotificationsTabBinding))] = "Open the Notifications tab when available.";
            entries[m_Setting.GetBindingKeyLocaleID(Mod.kNotificationsActionName)] = "Open Notifications";
            entries[m_Setting.GetOptionLabelLocaleID(nameof(Setting.PreCappingTabBinding))] = "Open Pre-capping";
            entries[m_Setting.GetOptionDescLocaleID(nameof(Setting.PreCappingTabBinding))] = "Open the Pre-capping tab when available.";
            entries[m_Setting.GetBindingKeyLocaleID(Mod.kPreCappingActionName)] = "Open Pre-capping";
            entries[m_Setting.GetOptionLabelLocaleID(nameof(Setting.CappingTabBinding))] = "Open Capping";
            entries[m_Setting.GetOptionDescLocaleID(nameof(Setting.CappingTabBinding))] = "Open the Capping tab when available.";
            entries[m_Setting.GetBindingKeyLocaleID(Mod.kCappingActionName)] = "Open Capping";
            entries[m_Setting.GetOptionLabelLocaleID(nameof(Setting.PostClosureTabBinding))] = "Open Post-closure";
            entries[m_Setting.GetOptionDescLocaleID(nameof(Setting.PostClosureTabBinding))] = "Open the Post-closure tab when available.";
            entries[m_Setting.GetBindingKeyLocaleID(Mod.kPostClosureActionName)] = "Open Post-closure";
            entries[m_Setting.GetOptionLabelLocaleID(nameof(Setting.ConversionTabBinding))] = "Open Conversion";
            entries[m_Setting.GetOptionDescLocaleID(nameof(Setting.ConversionTabBinding))] = "Open the Conversion tab when available.";
            entries[m_Setting.GetBindingKeyLocaleID(Mod.kConversionActionName)] = "Open Conversion";
            return entries;
        }

        public void Unload()
        {
        }
    }
}


