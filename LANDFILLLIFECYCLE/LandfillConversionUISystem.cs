using System;
using System.Collections.Generic;
using Colossal.UI.Binding;
using Game;
using Game.SceneFlow;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public partial class LandfillLifecycleUISystem
    {
        private enum ConversionAction { SaveDraft, Select, Begin, Pause, Abort, Reset, Soil, RedesignDraft,
            Rebuild, EnableDemolition, SelectReplacement, Demolish, AbortDemolition }
        private readonly List<(string key, ConversionAction action, int template, int choices)> m_ConversionRequests =
            new List<(string key, ConversionAction action, int template, int choices)>(8);
        private ValueBinding<string> m_ConversionState, m_MeadowPreviewGeometry;
        private ValueBinding<string> m_ConversionFeedback, m_RedesignFeedback;
        private bool m_ConversionMessageForRedesign;
        private ValueBinding<string> m_ConversionTiming;
        private Entity m_ConversionFeedbackTarget, m_ConversionAreaTarget;
        private string m_ConversionMessage = "";
        private float m_ConversionArea;
        private int m_ConversionAreaUpdates;
        private LandfillConversionSystem m_ConversionSystem;

        private ValueBinding<string> m_ParkStudyResult;
        private string m_ParkSnapshot = "";
        private System.Threading.Tasks.Task<string> m_ParkStudy;
        private bool m_DiscardStudy;

        private void SetParkSnapshot(string snapshot)
        {
            if (snapshot == m_ParkSnapshot) return;
            m_DiscardStudy = true;
            m_ParkStudyResult?.Update("");
            m_ParkSnapshot = snapshot;
            m_MeadowPreviewGeometry.Update(snapshot);
        }

        private void RequestParkStudy(string key, int shape)
        {
            var site = GetSelected();
            if (site == Entity.Null || key != LandfillKey(site) || !EntityManager.Exists(site) ||
                GameManager.instance == null || GameManager.instance.isGameLoading || (shape != 0 && shape != 2 && shape != 4)) return;
            if (shape == 0) { m_DiscardStudy = true; m_ParkStudyResult.Update(""); return; }
            if (m_ParkStudy != null) return;
            SetParkSnapshot(CapturePark(site,key));
            if (!m_ParkSnapshot.EndsWith("\"]]", StringComparison.Ordinal)) return;
            var map = m_Surface.ReadParkHeightmap(site);
            if (map == null || map.Levels.Length > 100000) return;
            var mounts = new List<(float2 center,float radius)>();
            if (EntityManager.HasBuffer<LandfillGradingMound>(site))
                foreach (var m in EntityManager.GetBuffer<LandfillGradingMound>(site,true))
                    mounts.Add((m.Center+map.Header.Offset.xz,m.Radius));
            var top = new HashSet<int2>();
            if (EntityManager.HasBuffer<LandfillSpreadTop>(site))
                foreach (var sample in EntityManager.GetBuffer<LandfillSpreadTop>(site,true)) top.Add(sample.Pixel);
            m_DiscardStudy = false;
            m_ParkStudyResult.Update(FormattableString.Invariant($"[\"{key}\",{shape}]"));
            // Only detached value arrays enter the worker. No entity or terrain access.
            m_ParkStudy = System.Threading.Tasks.Task.Run(() =>
            {
                var q = ParkEarthworks.Calculate(map.Levels,map.Header.Scale,ParkEarthworks.Shape.RollingHills,
                    tool:shape,mounds:mounts.ToArray(),spreadTop:top);
                int matched = 0;
                if (!q.Available) return FormattableString.Invariant($"[\"{key}\",{shape},null]");
                var result = new System.Text.StringBuilder(FormattableString.Invariant(
                    $"[\"{key}\",{shape},{q.SoilM3:R},{q.WidthM:R},{q.Hills},["));
                for (int i=0; i<map.Levels.Length; ++i)
                {
                    var v = map.Levels[i];
                    var next = q.Levels[i];
                    if (top.Contains(v.Pixel)) matched++;
                    if (!next.Pixel.Equals(v.Pixel) || next.Conversion < v.Conversion || next.Conversion < v.Cap ||
                        ((v.Block != 0 || top.Contains(v.Pixel)) && v.Conversion != next.Conversion))
                        return FormattableString.Invariant($"[\"{key}\",{shape},null]");
                    if (i > 0) result.Append(',');
                    result.Append((int)next.Conversion);
                }
                if (matched != top.Count) return FormattableString.Invariant($"[\"{key}\",{shape},null]");
                return result.Append("]]").ToString();
            });
        }

        private void RegisterConversionBindings()
        {
            m_ConversionSystem = World.GetOrCreateSystemManaged<LandfillConversionSystem>();
            RegisterParkConstruction();
            AddBinding(m_MeadowPreviewGeometry = new ValueBinding<string>(Group, "meadowPreviewGeometry", ""));
            AddBinding(m_ParkStudyResult = new ValueBinding<string>(Group, "parkStudyResult", ""));
            AddBinding(new TriggerBinding<string,int>(Group, "studyParkShape", RequestParkStudy));
            // Capture only when the Meadow viewer opens or requests a refresh.
            AddBinding(new TriggerBinding<string>(Group, "readMeadowPreview", key =>
            {
                var target = GetSelected();
                if (target == Entity.Null || key != LandfillKey(target) || !EntityManager.Exists(target) ||
                    GameManager.instance == null || GameManager.instance.isGameLoading) return;
                parkError=null;
                SetParkSnapshot(CapturePark(target, key));
            }));
            AddBinding(m_ConversionState = new ValueBinding<string>(Group, "conversionState", ""));
            AddBinding(m_ConversionFeedback = new ValueBinding<string>(Group, "conversionFeedback", ""));
            AddBinding(m_RedesignFeedback = new ValueBinding<string>(Group, "redesignFeedback", ""));
            AddBinding(m_ConversionTiming = new ValueBinding<string>(Group, "conversionTiming", ConversionTiming(1, 1, true)));
            AddBinding(new TriggerBinding<string, int, int>(Group, "saveConversionChoices",
                (key, template, choices) => QueueConversion(key, ConversionAction.SaveDraft, template, choices)));
            AddBinding(new TriggerBinding<string, int>(Group, "selectConversionPlan",
                (key, template) => QueueConversion(key, ConversionAction.Select, template)));
            AddBinding(new TriggerBinding<string>(Group, "beginConversion", key => QueueConversion(key, ConversionAction.Begin)));
            AddBinding(new TriggerBinding<string>(Group, "pauseConversion", key => QueueConversion(key, ConversionAction.Pause)));
            AddBinding(new TriggerBinding<string>(Group, "abortConversion", key => QueueConversion(key, ConversionAction.Abort)));
            AddBinding(new TriggerBinding<string>(Group, "resetConversion", key => QueueConversion(key, ConversionAction.Reset)));
            AddBinding(new TriggerBinding<string, int>(Group, "conversionSoil",
                (key, treatment) => QueueConversion(key, ConversionAction.Soil, choices: treatment)));
            AddBinding(new TriggerBinding<string, int, int>(Group, "saveConversionRedesign",
                (key, template, choices) => QueueConversion(key, ConversionAction.RedesignDraft, template, choices)));
            AddBinding(new TriggerBinding<string>(Group, "rebuildConversion", key => QueueConversion(key, ConversionAction.Rebuild)));
            AddBinding(new TriggerBinding<string, int>(Group, "enableConversionDemolition",
                (key, enabled) => QueueConversion(key, ConversionAction.EnableDemolition, choices: enabled)));
            AddBinding(new TriggerBinding<string, int>(Group, "selectReplacementTemplate",
                (key, template) => QueueConversion(key, ConversionAction.SelectReplacement, template)));
            AddBinding(new TriggerBinding<string>(Group, "demolishConversion", key => QueueConversion(key, ConversionAction.Demolish)));
            AddBinding(new TriggerBinding<string>(Group, "abortDemolition", key => QueueConversion(key, ConversionAction.AbortDemolition)));
        }

        private static string ConversionTiming(int main, int change, bool deliveries) =>
            $"[{(deliveries ? main * LandfillConversionWork.DeliveryDuration : 0)},{main * LandfillConversionWork.BuildDuration}," +
            $"{change * LandfillConversionTransition.RedesignRemoval},{change * LandfillConversionTransition.RedesignRebuild}," +
            $"{change * LandfillConversionTransition.RezoningDuration},{change * LandfillConversionTransition.DemolitionDuration}]";

        private void ResetConversionBindings()
        {
            m_ConversionRequests.Clear();
            m_ConversionFeedbackTarget = m_ConversionAreaTarget = Entity.Null;
            SetParkSnapshot("");
            m_ConversionMessage = "";
            m_ConversionArea = 0;
            m_ConversionAreaUpdates = 0;
        }

        private void QueueConversion(string key, ConversionAction action, int template = 0, int choices = 0)
        {
            if (m_Surface.MaintenanceLocksWork || GameManager.instance == null || GameManager.instance.gameMode != GameMode.Game ||
                GameManager.instance.isGameLoading || string.IsNullOrEmpty(key) || key.Length > 48 ||
                m_ConversionRequests.Count >= 8) return;
            m_ConversionRequests.Add((key, action, template, choices));
        }

        private string LandfillKey(Entity landfill) => $"{m_LoadRevision}/{landfill.Index}:{landfill.Version}";

        private Entity ResolveConversionLandfill(string key)
        {
            string[] parts = key.Split('/', ':');
            if (parts.Length != 3 || !int.TryParse(parts[0], out int revision) || revision != m_LoadRevision ||
                !int.TryParse(parts[1], out int index) || index < 0 ||
                !int.TryParse(parts[2], out int version) || version == 0) return Entity.Null;
            return new Entity { Index = index, Version = version };
        }

        private void ApplyConversionRequests()
        {
            foreach (var request in m_ConversionRequests)
            {
                Entity target = ResolveConversionLandfill(request.key);
                if ((request.action == ConversionAction.SaveDraft || request.action == ConversionAction.RedesignDraft)
                    && target != GetSelected()) continue;
                m_ConversionFeedbackTarget = target;
                m_ConversionMessageForRedesign = request.action == ConversionAction.RedesignDraft || request.action == ConversionAction.Rebuild;
                m_ConversionMessage = ApplyConversionRequest(target, request.action, request.template, request.choices);
            }
            m_ConversionRequests.Clear();
        }

        private string ApplyConversionRequest(Entity target, ConversionAction action, int template, int choices)
        {
            if (m_Surface.MaintenanceLocksWork) return "Lifecycle changes are locked while removal is underway.";
            if (!m_Closure.IsLandfill(target) || m_Closure.GetPhase(target) != LandfillLifecyclePhase.Closed)
                return "Select a closed landfill to save a conversion plan.";
            if (EntityManager.HasComponent<LandfillResetApproval>(target)) return "Finish or abort the grade reset before conversion.";
            bool hasWork = EntityManager.HasComponent<LandfillConversionWork>(target);
            if (action >= ConversionAction.RedesignDraft)
                return ApplyCompletedConversionRequest(target, action, template, choices, hasWork);
            if (action == ConversionAction.Pause || action == ConversionAction.Abort || action == ConversionAction.Reset)
                return ChangeConversionWork(target, action, hasWork);
            if (hasWork) return "Template choices are locked for this conversion.";
            if (action == ConversionAction.Soil) return m_Surface.ConversionSoil(target, choices);

            bool hasState = EntityManager.HasComponent<LandfillConversionState>(target);
            var saved = hasState ? EntityManager.GetComponentData<LandfillConversionState>(target)
                : new LandfillConversionState { Version = LandfillConversionState.CurrentVersion };
            if (!saved.IsSupported) return "This conversion plan uses a save format this build cannot edit.";
            if (action == ConversionAction.Begin)
            {
                if (!LandfillConversionState.IsTemplate(saved.Selected)) return "Select a conversion template first.";
                float area = m_Surface.ParkConversionArea(target);
                if (area <= 0) return "A readable landfill area is needed to calculate materials.";
                var inputs = LandfillWorkPolicy.CurrentInputs;
                int fee = inputs == LifecycleInputLevel.Financial ? LandfillWorkPolicy.Fee(area, saved.Selected == LandfillConversionState.Meadow ? 6 : 12) : 0;
                if (!LandfillWorkPolicy.CanPay(EntityManager, m_PlanningCity.City, fee))
                    return $"The city needs {fee:N0} to begin conversion.";
                m_ConversionSystem.BeginConversionWork(target, area, saved, inputs, LandfillWorkPolicy.CurrentTimeScale);
                LandfillWorkPolicy.Pay(EntityManager, m_PlanningCity.City, fee);
                Mod.log.Info($"PRE-CONVERSION STARTED facility={target} template={saved.Selected} area={area}");
                return LandfillWorkPolicy.MaterialPercent(inputs) == 0 ? "Conversion started." :
                    "Conversion started. Material deliveries will begin if stock is needed.";
            }

            if (!LandfillConversionState.IsTemplate(template) || !LandfillConversionState.AreChoicesValid(choices))
                return "The template or its settings are unavailable.";
            if (action == ConversionAction.SaveDraft) saved.SaveDraft(template, choices);
            else saved.Select(template);
            if (hasState) EntityManager.SetComponentData(target, saved);
            else EntityManager.AddComponentData(target, saved);
            Mod.log.Info($"CONVERSION SAVED facility={target} selected={saved.Selected} " +
                $"planChoices={saved.PlanChoices} meadowDraft={saved.MeadowDraft} solarDraft={saved.SolarDraft}");
            return action == ConversionAction.SaveDraft ? "Customization recorded. Save the city to keep it after reload."
                : "Conversion plan recorded. Save the city to keep it after reload.";
        }

        private string ApplyCompletedConversionRequest(Entity target, ConversionAction action, int template, int choices, bool hasWork)
        {
            if (!hasWork || !EntityManager.HasComponent<LandfillConversionState>(target))
                return "Complete a conversion before making changes.";
            var work = EntityManager.GetComponentData<LandfillConversionWork>(target);
            var plan = EntityManager.GetComponentData<LandfillConversionState>(target);
            if (work.Step != ConversionStep.Converted || !plan.IsSupported || !LandfillConversionState.IsTemplate(plan.Selected) ||
                work.Area <= 0 || float.IsNaN(work.Area) || float.IsInfinity(work.Area))
                return "A completed conversion with a readable plan is required.";
            bool hasChange = EntityManager.HasComponent<LandfillConversionTransition>(target);
            var change = hasChange ? EntityManager.GetComponentData<LandfillConversionTransition>(target) : default;
            var policy = LandfillWorkPolicy.Read(EntityManager, target);
            if (action == ConversionAction.AbortDemolition)
            {
                if (change.Kind != ConversionTransitionKind.Demolition || change.Elapsed >= LandfillConversionTransition.RezoningDuration)
                    return "Demolition can only be aborted while rezoning approval is pending.";
                int refund = policy.ChangeInputs == LifecycleInputLevel.Financial
                    ? LandfillWorkPolicy.Fee(work.Area, change.Replacement == LandfillConversionState.Meadow ? 9 : 15) : 0;
                if (refund > 0 && !LandfillWorkPolicy.Refund(EntityManager, m_PlanningCity.City, refund))
                    return "City funds are temporarily unavailable. Try again before approval.";
                m_ConversionSystem.CancelRezoningDeliveries(target, work, plan, change);
                change.Kind = ConversionTransitionKind.None;
                change.Elapsed = 0;
                EntityManager.SetComponentData(target, change);
                Notify(target, LandfillNotice.DemolitionAborted);
                return "Demolition aborted. The existing conversion was retained.";
            }
            if (change.Active) return "A confirmed conversion change is underway.";

            string feedback;
            switch (action)
            {
                case ConversionAction.RedesignDraft:
                    if (template != plan.Selected || !LandfillConversionState.AreChoicesValid(choices))
                        return "Choose valid options for the existing template.";
                    change.RedesignChoicesPlusOne = choices == plan.PlanChoices ? 0 : choices + 1;
                    feedback = change.RedesignChoicesPlusOne == 0 ? "The options match the current conversion."
                        : "Redesign saved. Confirm the rebuild when ready.";
                    break;
                case ConversionAction.Rebuild:
                    if (change.RedesignChoicesPlusOne == 0 ||
                        !LandfillConversionState.AreChoicesValid(change.RedesignChoicesPlusOne - 1))
                        return "Save different options before rebuilding.";
                    change.Kind = ConversionTransitionKind.Redesign;
                    change.Elapsed = 0;
                    feedback = "Redesign started. Removing the existing configuration.";
                    break;
                case ConversionAction.EnableDemolition:
                    change.DemolitionEnabled = choices == 1;
                    if (!change.DemolitionEnabled) change.Replacement = change.ReplacementChoices = 0;
                    feedback = change.DemolitionEnabled ? "Choose a replacement template above." : "Demolition planning disabled.";
                    break;
                case ConversionAction.SelectReplacement:
                    if (!change.DemolitionEnabled || !LandfillConversionState.IsTemplate(template) || template == plan.Selected)
                        return "Enable demolition and choose a different template.";
                    change.Replacement = template;
                    change.ReplacementChoices = template == LandfillConversionState.Meadow ? plan.MeadowDraft : plan.SolarDraft;
                    feedback = "Replacement template selected. Review demolition before confirming.";
                    break;
                case ConversionAction.Demolish:
                    if (!change.DemolitionEnabled || !LandfillConversionState.IsTemplate(change.Replacement) ||
                        change.Replacement == plan.Selected || !LandfillConversionState.AreChoicesValid(change.ReplacementChoices))
                        return "Choose a different replacement template before confirming.";
                    policy.CaptureChange();
                    int fee = policy.ChangeInputs == LifecycleInputLevel.Financial
                        ? LandfillWorkPolicy.Fee(work.Area, change.Replacement == LandfillConversionState.Meadow ? 9 : 15) : 0;
                    if (!LandfillWorkPolicy.CanPay(EntityManager, m_PlanningCity.City, fee))
                        return $"The city needs {fee:N0} for demolition and the replacement conversion.";
                    change.SetDemolitionBudget(work.Area, m_ConversionSystem.InventoryFor(target, work, plan), policy.ChangeInputs);
                    LandfillWorkPolicy.Pay(EntityManager, m_PlanningCity.City, fee);
                    change.Kind = ConversionTransitionKind.Demolition;
                    change.Elapsed = 0;
                    feedback = "Demolition confirmed. The rezoning approval timer has started.";
                    break;
                default:
                    return "";
            }
            if (hasChange) EntityManager.SetComponentData(target, change);
            else EntityManager.AddComponentData(target, change);
            if (change.Active)
            {
                if (change.Kind == ConversionTransitionKind.Redesign) policy.CaptureChange();
                policy.Store(EntityManager, target);
            }
            if (change.Active)
            {
                Notify(target, change.Kind == ConversionTransitionKind.Redesign ? LandfillNotice.RedesignStarted : LandfillNotice.RezoningRequested);
                Mod.log.Info($"CONVERSION {change.Kind} CONFIRMED facility={target} replacement={change.Replacement}");
            }
            return feedback;
        }

        private string ChangeConversionWork(Entity target, ConversionAction action, bool hasWork)
        {
            if (!hasWork) return "There is no active conversion.";
            var work = EntityManager.GetComponentData<LandfillConversionWork>(target);
            if (action == ConversionAction.Reset)
            {
                if (Mod.CurrentSettings?.EnableDevelopmentStateReset != true || work.Step != ConversionStep.Converted ||
                    m_Closure.IsConversionRunning(target))
                    return "Only a completed conversion can be reset.";
                m_ConversionSystem.ClearConversionWork(target);
                Notify(target, LandfillNotice.ResetToClosed);
                Mod.log.Info($"CONVERSION RESET facility={target}");
                return "Conversion reset. The landfill is Closed and the saved template is ready to edit.";
            }
            if (action == ConversionAction.Abort)
            {
                if (!work.CanAbort) return "The conversion abort window has expired.";
                m_ConversionSystem.ClearConversionWork(target);
                Notify(target, LandfillNotice.ResetToClosed);
                Mod.log.Info($"CONVERSION ABORTED facility={target} elapsedTicks={work.Elapsed}");
                return "Conversion aborted. Template editing is available again.";
            }
            if (work.Step == ConversionStep.Converted) return "Conversion is already complete.";
            work.Paused = !work.Paused;
            EntityManager.SetComponentData(target, work);
            Mod.log.Info($"CONVERSION HOLD facility={target} paused={work.Paused} elapsedTicks={work.Elapsed}");
            return work.Paused ? "Conversion paused." : "Conversion resumed.";
        }

        private void PublishConversionState(Entity landfill, string key)
        {
            PublishParkJob(landfill,key);
            if (landfill != m_ConversionAreaTarget && !m_ParkSnapshot.StartsWith("[\"" + key + "\",")) SetParkSnapshot("");
            if (m_ParkStudy != null && m_ParkStudy.IsCompleted)
            {
                var task = m_ParkStudy;
                m_ParkStudy = null;
                if (task.IsFaulted) Mod.log.Warn("Parks preview unavailable: " + task.Exception.GetBaseException().Message);
                if (!m_DiscardStudy && landfill != Entity.Null)
                {
                    SetParkSnapshot(CapturePark(landfill,key));
                    if (!m_DiscardStudy) m_ParkStudyResult.Update(task.IsFaulted ? "" : task.Result);
                }
            }
            int scale = LandfillWorkPolicy.CurrentTimeScale;
            var inputs = LandfillWorkPolicy.CurrentInputs;
            string timing = ConversionTiming(scale, scale, LandfillWorkPolicy.MaterialPercent(inputs) > 0);
            if (landfill == Entity.Null)
            {
                m_ConversionTiming.Update(timing);
                m_ConversionState.Update("");
                m_ConversionAreaTarget = Entity.Null;
                SetParkSnapshot("");
                m_ConversionFeedback.Update("");
                m_RedesignFeedback.Update("");
                return;
            }

            bool selectionChanged = m_ConversionAreaTarget != landfill;
            if (selectionChanged || --m_ConversionAreaUpdates <= 0)
            {
                m_ConversionAreaTarget = landfill;
                m_ConversionArea = m_Surface.ParkConversionArea(landfill);
                m_ConversionAreaUpdates = 30;
            }
            bool hasState = EntityManager.HasComponent<LandfillConversionState>(landfill);
            var saved = hasState ? EntityManager.GetComponentData<LandfillConversionState>(landfill)
                : new LandfillConversionState { Version = LandfillConversionState.CurrentVersion };
            string run = "null";
            string changePayload = "null";
            string stock = "[0,0,0]";
            if (EntityManager.HasComponent<LandfillConversionWork>(landfill))
            {
                var work = EntityManager.GetComponentData<LandfillConversionWork>(landfill);
                var inventory = m_ConversionSystem.InventoryFor(landfill, work, saved);
                stock = inventory.Stock.ToPayload();
                int deliveryLeft = Math.Max(0, LandfillConversionWork.DeliveryDuration - work.Elapsed);
                int abortLeft = Math.Max(0, LandfillConversionWork.AbortDeadline - work.Elapsed);
                var policy = LandfillWorkPolicy.Read(EntityManager, landfill);
                int runScale = policy.TimeScale;
                int percent = LandfillWorkPolicy.MaterialPercent(policy.Inputs);
                int blocked = m_ConversionSystem.IsDeliveryBlocked(landfill) ? 1 : 0;
                run = FormattableString.Invariant(
                    $"[{(int)work.Step},{(work.Paused ? 1 : 0)},{work.Area},{work.DeliveredPercent},{deliveryLeft * runScale},{work.BuildRemaining * runScale},{abortLeft * runScale},{LandfillConversionWork.DeliveryDuration * runScale},{LandfillConversionWork.BuildDuration * runScale},{percent},{blocked}]");
                if (work.Step == ConversionStep.Converted)
                {
                    var change = EntityManager.HasComponent<LandfillConversionTransition>(landfill)
                        ? EntityManager.GetComponentData<LandfillConversionTransition>(landfill) : default;
                    int changeScale = change.Active ? policy.ChangeTimeScale : scale;
                    var changeInputs = change.Active ? policy.ChangeInputs : inputs;
                    if (change.Active)
                        timing = ConversionTiming(changeScale, changeScale, LandfillWorkPolicy.MaterialPercent(changeInputs) > 0);
                    changePayload = ConversionChangePayload(work, inventory, change, changeInputs, changeScale);
                }
            }
            else if (EntityManager.HasComponent<LandfillMaterialInventory>(landfill))
                stock = EntityManager.GetComponentData<LandfillMaterialInventory>(landfill).Stock.ToPayload();
            m_ConversionTiming.Update(timing);
            m_ConversionState.Update(FormattableString.Invariant(
                $"[\"{key}\",{m_ConversionArea},{saved.Selected},{saved.PlanChoices},{saved.MeadowDraft},{saved.SolarDraft},{(saved.IsSupported ? 1 : 0)},{run},{changePayload},{stock}]"));
            string feedback = m_ConversionFeedbackTarget == landfill ? m_ConversionMessage : "";
            m_ConversionFeedback.Update(m_ConversionMessageForRedesign ? "" : feedback);
            m_RedesignFeedback.Update(m_ConversionMessageForRedesign ? feedback : "");
            if (selectionChanged && hasState)
                Mod.log.Info($"CONVERSION READ facility={landfill} selected={saved.Selected} " +
                    $"planChoices={saved.PlanChoices} meadowDraft={saved.MeadowDraft} solarDraft={saved.SolarDraft}");
        }

        private static string ConversionChangePayload(LandfillConversionWork work, LandfillMaterialInventory inventory,
            LandfillConversionTransition change, LifecycleInputLevel inputs, int scale)
        {
            if (change.Kind != ConversionTransitionKind.Demolition) change.SetDemolitionBudget(work.Area, inventory, inputs);
            var wanted = LandfillMaterialAmounts.ForTemplate(change.Replacement, change.ReplacementChoices, work.Area)
                .Scale(LandfillWorkPolicy.MaterialPercent(inputs), 100);
            var net = change.DemolitionDeliveries + change.ReplacementDeficit;
            var received = change.DemolitionDeliveries.Scale(LandfillConversionWork.DeliveryPercent(change.Elapsed), 100);
            int progress = change.DemolitionProgress;
            int duration = LandfillConversionTransition.DemolitionDuration;
            var recovered = change.Recovery.Scale(progress, duration);
            var early = change.EarlyReplacement.Scale(progress, duration);
            return $"[{(int)change.Kind},{(change.DemolitionEnabled ? 1 : 0)},{change.RedesignChoicesPlusOne}," +
                $"{change.Replacement},{change.ReplacementChoices},{change.Elapsed * scale},{change.DemolitionCost.ToPayload()}," +
                $"{change.Recovery.ToPayload()},{wanted.ToPayload()},{net.ToPayload()},{received.ToPayload()}," +
                $"{recovered.ToPayload()},{early.ToPayload()},{change.DemolitionDeliveries.ToPayload()}]";
        }
    }
}
