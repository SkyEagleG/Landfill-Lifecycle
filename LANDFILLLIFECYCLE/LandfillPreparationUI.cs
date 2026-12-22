using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Colossal.UI.Binding;
using Game;
using Unity.Entities;
using Unity.Mathematics;

namespace LANDFILLLIFECYCLE
{
    public partial class LandfillLifecycleUISystem
    {
        private LandfillPreparationSystem m_Preparation;
        private ValueBinding<string> lateTimer, lateMessage;
        private sealed class LateJob {
            public Entity Site;
            public string Prefix,Sections;
            public int Edge,Ratio,Stage,Loose,GrassArea,Placed;
            public bool AwaitingCover;
            public int[] Times;
            public uint Frame,Elapsed;
            public string Result;
        }
        private LateJob workLate;
        private void TickLate(){
            var j=workLate;if(j==null)return;
            var sim=World.GetExistingSystemManaged<Game.Simulation.SimulationSystem>();
            try{
                if(!EntityManager.Exists(j.Site))throw new InvalidOperationException("Site unavailable.");
                uint now=sim.frameIndex;
                if(sim.selectedSpeed>0)j.Elapsed+=unchecked(now-j.Frame);j.Frame=now;
                uint ticks=CoverStageClock.TicksPerSecond;
                if(j.Elapsed>=j.Times[j.Stage]*ticks){
                    if(j.Stage==2||j.Stage==7){
                        if(!m_Surface.LateCoverReady(j.Site,j.Stage==7,ref j.AwaitingCover))return;
                        j.AwaitingCover=false;
                    }else if(j.Stage==4){
                        float speed=sim.selectedSpeed;
                        try{
                            sim.selectedSpeed=0;
                            j.Result=m_Preparation.LateBank(j.Site,j.Edge,-j.Ratio,j.Sections);
                        }finally{sim.selectedSpeed=speed;}
                        if(!j.Result.StartsWith("Completed."))throw new InvalidOperationException(j.Result);
                    }else if(j.Stage==1||j.Stage==5)m_Surface.LateWorkStage(j.Site,j.Stage==1?0:5);
                    Mod.log.Info($"LATE_WORK edge={j.Edge} finishedStage={j.Stage}");
                    j.Elapsed=0;j.Stage++;
                    if(j.Stage==j.Times.Length){
                        m_Preparation.PublishLatePark(j.Site);
                        lateMessage.Update(j.Prefix+j.Result);workLate=null;lateTimer.Update("");return;
                    }
                }
                int Delivery(int order){
                    uint tail=(uint)Math.Max(1,j.Times[order]/3)*ticks;
                    uint remain=j.Stage<order?tail*2:j.Stage==order?(uint)j.Times[order]*ticks+tail-j.Elapsed:j.Stage==order+1&&j.Elapsed<tail?tail-j.Elapsed:0;
                    return LandfillSurfacePrototype.CapDeliveryPercent(remain,tail);
                }
                int delivered=Delivery(3);
                lateTimer.Update(j.Prefix+j.Stage+"|"+j.Elapsed+"|"+ticks+"|"+string.Join(",",j.Times)+"|"+delivered+"|"+j.Loose+"|"+Delivery(6)+"|"+j.GrassArea+"|"+j.Placed);
            }catch(Exception ex){
                Mod.log.Warn("LATE_WORK "+ex);
                m_Surface.LateWorkStage(j.Site,4);
                if(j.Stage>=3&&j.Stage<7)m_Surface.RecoverLateGrass(j.Site);
                lateMessage.Update(j.Prefix+(j.Result?.StartsWith("Completed.")==true?"Soil placed. Finishing failed. "+ex.Message:"Stopped. "+ex.Message));
                workLate=null;lateTimer.Update("");
            }
        }
        private ValueBinding<string> m_PreparationData, m_PreparationFeedback;
        private ValueBinding<string> m_GradingDraft;
        private ValueBinding<string> m_GradingCornerFinish;
        private ValueBinding<string> m_PlayerOutwardTopsoil, m_PreparationWorkTimers;
        private ValueBinding<string> m_BoundaryPrompt;
        private ValueBinding<string> m_RegradePanel, m_RegradeFeedback, m_DevelopmentGradeResetBlocker, m_CouncilBlocker;
        private ValueBinding<int> m_DevelopmentGradeResetProgress;
        private ValueBinding<bool> m_PlayerOutwardWorking, m_GradingReadyForCapping;
        private Entity m_CornerFinishSite;
        private string m_CornerFinishDraft;
        private ValueBinding<string> m_GradingProfiles, m_GradingTerrain;
        private ValueBinding<string> m_LivePlatSurvey;
        private ValueBinding<bool> m_PhysicalGradingPreview;
        private ValueBinding<bool> m_EditorEarthwork;
        private ValueBinding<string> m_PlatFeatures, m_PlatSurveyFeedback, m_DraftSaveStatus;
        private ValueBinding<int> m_PlatProgress;
        private ValueBinding<string> m_FarmReview;
        private ValueBinding<bool> m_PreparationAllowsCover;
        private ValueBinding<bool> m_GradingPlanApproved;
        private ValueBinding<bool> m_PreparationAllowsDevelopmentCover;
        private ValueBinding<bool> m_TimedPreparationAvailable;
        private Entity m_PreparationFeedbackSite;
        private string m_PreparationMessage = "";
        private Entity m_DraftSaveSite;
        private ValueBinding<bool> m_ParkPaused;
        private ValueBinding<string> m_GradeHeights, m_ParkTest;
        private void ReadGradeHeights(string key, int id)
        {
            var site = GetSelected();
            m_GradeHeights.Update($"[{id}]");
            if (site==Entity.Null || key!=LandfillKey(site) || Mod.CurrentSettings?.ShowDevelopmentTab!=true ||
                !EntityManager.HasComponent<LandfillPreparationProject>(site) ||
                !EntityManager.HasBuffer<LandfillParkRevision>(site) || !EntityManager.HasBuffer<LandfillParkSample>(site)) return;
            var project=EntityManager.GetComponentData<LandfillPreparationProject>(site);
            var history=EntityManager.GetBuffer<LandfillParkRevision>(site,true);
            if(history.Length==0)return;
            var h=history[history.Length-1];
            var cells=EntityManager.GetBuffer<LandfillParkSample>(site,true);
            if(h.Revision!=project.Revision || h.Area!=project.Area || h.Samples.x<0 || h.Samples.y<=0 ||
                h.Samples.y>cells.Length-h.Samples.x || !(h.Scale.y>0))return;
            var data=new System.Text.StringBuilder();
            data.Append(FormattableString.Invariant($"[{id},{h.Revision},{h.Scale.y:R},{h.Offset.y:R}"));
            DynamicBuffer<LandfillLowFillSample> fill=default;
            if(id<0){
                if(!EntityManager.HasBuffer<LandfillLowFillSample>(site))return;
                fill=EntityManager.GetBuffer<LandfillLowFillSample>(site,true);
                if(fill.Length!=h.Samples.y)return;
            }
            for(int i=0;i<h.Samples.y;i++){
                var cell=cells[h.Samples.x+i];
                if(id<0&&(fill[i].Revision!=h.Revision||!fill[i].Pixel.Equals(cell.Pixel)))return;
                data.Append(',').Append(cell.Pixel.x).Append(',').Append(cell.Pixel.y).Append(',').Append(id<0?fill[i].Height:cell.After);
            }
            m_GradeHeights.Update(data.Append(']').ToString());
        }
        private ValueBinding<string> m_SoilPreview;
        private bool m_PreviewOnly;
        private (Entity site, int id, int progress) m_PreviousSave;
        private Entity m_RecommendationSearchSite, m_RecommendationReviewSite;
        private int m_RecommendationReviewId;
        private string m_RecommendationReviewResult = "";
        private ValueBinding<bool> m_ConfirmedRecommendation;
        private ValueBinding<string> m_RecommendationReview;
        private ValueBinding<string> m_SearchKey;
        private int m_DraftSaveId, m_DraftSaveProgress;
        private int m_RecommendationTrace;
        private Task<LandfillPreparationSystem.PlayerOutwardPlan> m_PlayerOutwardFit;
        private int m_PendingOutwardCells;
        private string m_DraftSaveRequest;
        private string m_DraftSaveEarthwork;
        private string m_DraftSaveTopsoil;
        private string m_DraftSaveCornerFinish;
        private float m_DraftSaveMaxStep;
        private LandfillPreparationSystem.ShoulderReview m_ShoulderReview;
        private float m_DraftSaveDeadline;
        private Entity m_EngineerCheckSite;
        private string m_EngineerDraft;
        private string m_EngineerCornerFinish;
        private bool m_EngineerRetryFromNotice;

        private void RegisterPreparationBindings()
        {
            m_Preparation = World.GetOrCreateSystemManaged<LandfillPreparationSystem>();
            AddBinding(m_PreparationData = new ValueBinding<string>(Group, "preparationData", ""));
            AddBinding(m_GradingDraft = new ValueBinding<string>(Group, "gradingDraft", ""));
            AddBinding(m_GradingCornerFinish = new ValueBinding<string>(Group, "gradingCornerFinish", ""));
            AddBinding(m_PlayerOutwardTopsoil = new ValueBinding<string>(Group, "playerOutwardTopsoil", ""));
            AddBinding(m_PreparationWorkTimers = new ValueBinding<string>(Group, "preparationWorkTimers", ""));
            AddBinding(m_BoundaryPrompt = new ValueBinding<string>(Group,"boundaryPrompt",""));
            AddBinding(new TriggerBinding<int>(Group,"answerBoundary",id =>
                World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>()?.AnswerBoundary(GetSelected(),id)));
            AddBinding(m_RegradePanel = new ValueBinding<string>(Group, "regradePanel", ""));
            AddBinding(m_RegradeFeedback = new ValueBinding<string>(Group, "regradeFeedback", ""));
            AddBinding(m_CouncilBlocker = new ValueBinding<string>(Group, "councilBlocker", ""));
            AddBinding(m_DevelopmentGradeResetProgress = new ValueBinding<int>(Group, "developmentGradeResetProgress", 0));
            AddBinding(m_DevelopmentGradeResetBlocker = new ValueBinding<string>(Group, "developmentGradeResetBlocker", ""));
            AddBinding(new TriggerBinding<string>(Group, "resetGradeDesign", key =>
            {
                Entity site = GetSelected();
                if (key == LandfillKey(site)) m_Preparation.RequestDevelopmentGradeReset(site);
            }));
            AddBinding(new TriggerBinding<string, int>(Group, "regradeAction", (key, action) =>
            {
                Entity site = GetSelected();
                if (key == LandfillKey(site)) m_Preparation.SetRegradeWork(site, action);
            }));
            AddBinding(m_PlayerOutwardWorking = new ValueBinding<bool>(Group, "playerOutwardWorking", false));
            AddBinding(m_GradingReadyForCapping = new ValueBinding<bool>(Group, "gradingReadyForCapping", false));
            AddBinding(m_GradingProfiles = new ValueBinding<string>(Group, "gradingProfiles", ""));
            AddBinding(m_GradingTerrain = new ValueBinding<string>(Group, "gradingTerrain", ""));
            AddBinding(m_LivePlatSurvey = new ValueBinding<string>(Group, "livePlatSurvey", ""));
            AddBinding(m_PhysicalGradingPreview = new ValueBinding<bool>(Group, "physicalGradingPreview", false));
            AddBinding(m_EditorEarthwork = new ValueBinding<bool>(Group, "editorEarthwork", false));
            AddBinding(m_PlatFeatures = new ValueBinding<string>(Group, "platFeatures", ""));
            AddBinding(m_PlatSurveyFeedback = new ValueBinding<string>(Group, "platSurveyFeedback", ""));
            AddBinding(m_PlatProgress = new ValueBinding<int>(Group, "platSurveyProgress", 0));
            AddBinding(m_FarmReview = new ValueBinding<string>(Group, "farmReview", ""));
            AddBinding(new TriggerBinding<string,string>(Group, "reviewShoulderFarm", (key,id) =>
            {
                Entity site=GetSelected();
                if(!m_Closure.IsLandfill(site) || LandfillKey(site)!=key) return;
                m_PreparationFeedbackSite=site;
                m_PreparationMessage=m_Preparation.ReviewShoulderFarm(site,id);
            }));
            AddBinding(new TriggerBinding<string,string>(Group, "clearFarmReview", (key,offer) =>
            {
                Entity site=GetSelected();
                if (!m_Closure.IsLandfill(site) || LandfillKey(site)!=key) return;
                m_PreparationFeedbackSite=site;
                m_PreparationMessage=m_Preparation.ConfirmFarmRemoval(site,offer);
            }));
            AddBinding(m_DraftSaveStatus = new ValueBinding<string>(Group, "draftSaveStatus", ""));
            AddBinding(m_PreparationFeedback = new ValueBinding<string>(Group, "preparationFeedback", ""));
            AddBinding(m_PreparationAllowsCover = new ValueBinding<bool>(Group, "preparationAllowsCover", true));
            AddBinding(m_GradingPlanApproved = new ValueBinding<bool>(Group, "gradingPlanApproved", false));
            AddBinding(m_PreparationAllowsDevelopmentCover = new ValueBinding<bool>(Group, "preparationAllowsDevelopmentCover", true));
            AddBinding(m_TimedPreparationAvailable = new ValueBinding<bool>(Group, "timedPreparationAvailable", false));
            AddBinding(new TriggerBinding<string>(Group, "surveyPreparation", key => ChangePreparation(key, "survey")));
            AddBinding(new TriggerBinding<string, int>(Group, "quotePreparation", (key, design) => ChangePreparation(key, "quote", design)));
            AddBinding(new TriggerBinding<string, int>(Group, "acceptPreparation", (key, token) => ChangePreparation(key, "accept", token)));
            AddBinding(new TriggerBinding<string>(Group, "pausePreparation", key => ChangePreparation(key, "pause")));
            AddBinding(new TriggerBinding<string>(Group, "resumePreparation", key => ChangePreparation(key, "resume")));
            AddBinding(new TriggerBinding<string, string, int>(Group, "saveGradingDraft", QueueGradingDraftSave));
            AddBinding(m_ParkPaused=new ValueBinding<bool>(Group,"parkPaused",false));
            var late=new ValueBinding<string>(Group,"lateBankResult","");
            AddBinding(late);lateMessage=late;
            AddBinding(lateTimer=new ValueBinding<string>(Group,"lateTimer",""));
            var probe=new ValueBinding<string>(Group,"lateProbe","");
            AddBinding(probe);
            var choices=new ValueBinding<string>(Group,"lateBankChoices","");
            AddBinding(choices);
            AddBinding(new TriggerBinding<string,int,int>(Group,"lateBank",(payload,edge,ratio)=>{
                var parts=payload.Split('#');
                if(parts.Length!=2)return;
                string key=parts[0];
                var site=GetSelected();
                if(site==Entity.Null||key!=LandfillKey(site))return;
                string response;
                if(workLate!=null)return;
                if(edge<0&&ratio==0){
                    try{probe.Update(key+"|"+(-edge)+"|"+m_Preparation.LateProbe(site,-edge,parts[1]));}
                    catch(Exception ex){probe.Update(key+"|"+(-edge)+"|"+ex.Message);}
                    return;
                }
                try{
                    if(ratio<0){
                        response=m_Preparation.LateBank(site,edge,-ratio,parts[1],true);
                        string prefix=key+"|"+edge+"|"+(-ratio)+"|";
                        if(response.StartsWith("READY|")){
                            workLate=new LateJob{Site=site,Prefix=prefix,Sections=parts[1],Edge=edge,Ratio=-ratio,
                                Placed=m_Preparation.LatePlaced,Loose=m_Preparation.LateLoose,GrassArea=m_Preparation.LateGrassArea,Times=m_Preparation.LateTimes,Frame=World.GetExistingSystemManaged<Game.Simulation.SimulationSystem>().frameIndex};
                            late.Update(prefix+"Work confirmed.");TickLate();return;
                        }
                        if(response.StartsWith("READY|"))response="Estimate changed. Check the edge again.";
                    }else response=m_Preparation.LateBank(site,edge,ratio,parts[1]);
                }
                catch(Exception ex){Mod.log.Warn("LATE_BANK "+ex);response="Unable to finish bank check. "+ex.Message;}
                Mod.log.Info($"LATE_RESULT edge={edge} request={ratio} {response}");
                if(ratio==0){late.Update("");choices.Update(key+"|"+edge+"|"+response);}
                else late.Update(key+"|"+edge+"|"+System.Math.Abs(ratio)+"|"+response);
            }));
            AddBinding(m_ParkTest=new ValueBinding<string>(Group,"parkTest",""));
            AddBinding(new TriggerBinding<string>(Group,"gradeTrace",line=>{
                if(!string.IsNullOrEmpty(line)&&line.Length<=280)
                    Mod.log.Info("GRADE_CLIENT "+line.Replace('\n',' ').Replace('\r',' '));
            }));
            AddBinding(new TriggerBinding<string,int>(Group,"parkFill",(key,mode)=>{
                var site=GetSelected();
                if(site!=Entity.Null && key==LandfillKey(site) && Mod.CurrentSettings?.ShowDevelopmentTab==true)
                    m_ParkTest.Update(key+"|"+m_Preparation.ParkFill(site,mode));
            }));
            AddBinding(m_GradeHeights=new ValueBinding<string>(Group,"gradeHeights",""));
            AddBinding(new TriggerBinding<string,int>(Group,"readGradeHeights",ReadGradeHeights));
            AddBinding(new TriggerBinding<string>(Group,"repairHybridBank",key=>{
                var site=GetSelected();
                if(site!=Entity.Null && key==LandfillKey(site) && Mod.CurrentSettings?.ShowDevelopmentTab==true)
                    m_Preparation.RepairHybridBank(site);
            }));
            AddBinding(m_SoilPreview = new ValueBinding<string>(Group, "gradingSoilPreview", ""));
            AddBinding(new TriggerBinding<string, string, int>(Group, "previewGradingSoil", PreviewGradingSoil));
            AddBinding(new TriggerBinding<string>(Group, "conductPlatSurvey", ConductPreparationSurvey));
            AddBinding(m_SearchKey = new ValueBinding<string>(Group, "searchKey", ""));
            AddBinding(m_ConfirmedRecommendation = new ValueBinding<bool>(Group, "confirmedRecommendation", false));
            AddBinding(m_RecommendationReview = new ValueBinding<string>(Group, "recommendationReview", ""));
            AddBinding(new TriggerBinding<string, int>(Group, "reviewConfirmedRecommendation", ReviewConfirmedRecommendation));
            AddBinding(new TriggerBinding<string, bool>(Group, "confirmRecommendedGrade", ConfirmRecommendedGrade));
            AddBinding(new TriggerBinding<string, bool>(Group, "setRecommendationSearchActive", (key, active) =>
            {
                if (!active)
                {
                    if (key == LandfillKey(m_RecommendationSearchSite)) m_RecommendationSearchSite = Entity.Null;
                    return;
                }
                Entity site = GetSelected();
                if (key == LandfillKey(site) && m_Closure.IsLandfill(site)) m_RecommendationSearchSite = site;
            }));
        }

        private bool ReadRecommendationStamp(Entity site, out LandfillRecommendedGradeStamp stamp)
        {
            stamp = default;
            if (!m_Closure.IsLandfill(site) || !EntityManager.HasComponent<LandfillRecommendedGradeStamp>(site)) return false;
            string draft = m_Preparation.ReadGradingDraft(site);
            stamp = EntityManager.GetComponentData<LandfillRecommendedGradeStamp>(site);
            return LandfillPreparationSystem.IsApprovedGradingDraft(draft) &&
                math.all(stamp.Draft == LandfillPreparationSystem.RecommendationHash(draft));
        }

        private void ConfirmRecommendedGrade(string key, bool confirmed)
        {
            Entity site = GetSelected();
            if (key != LandfillKey(site) || !ReadRecommendationStamp(site, out var stamp)) return;
            stamp.Confirmed = confirmed ? 1 : 0;
            EntityManager.SetComponentData(site, stamp);
        }

        private void ReviewConfirmedRecommendation(string key, int id)
        {
            Entity site = GetSelected();
            if (key != LandfillKey(site) || !m_Closure.IsLandfill(site)) return;
            m_RecommendationReviewSite = site;
            m_RecommendationReviewId = id;
            m_RecommendationReviewResult = "changed";
            if (!ReadRecommendationStamp(site, out var stamp) || stamp.Confirmed == 0) return;
            if (m_Preparation.PlatSurveyProgress > 0)
            {
                m_RecommendationReviewResult = "failed";
                return;
            }
            ConductPreparationSurvey(key);
            m_RecommendationReviewResult = m_Preparation.PlatSurveyProgress > 0 ? "checking" : "failed";
        }

        private void PublishRecommendationReview(Entity site)
        {
            bool hasConfirmed = ReadRecommendationStamp(site, out var stamp) && stamp.Confirmed != 0;
            m_ConfirmedRecommendation.Update(hasConfirmed);
            if (site != m_RecommendationReviewSite || site == Entity.Null)
            {
                m_RecommendationReview.Update("");
                return;
            }
            if (m_RecommendationReviewResult == "checking" && m_Preparation.PlatSurveyProgress == 0)
            {
                if (hasConfirmed && m_Preparation.ReadRecommendationObstacles(site, out var fresh))
                    m_RecommendationReviewResult = math.all(stamp.Obstacles == fresh) ? "unchanged" : "changed";
                else
                    m_RecommendationReviewResult = m_Preparation.ReadLivePlatSurvey(site).Length > 0 ? "changed" : "failed";
                Mod.log.Info($"RECOMMENDATION REVIEW site={site} result={m_RecommendationReviewResult}");
            }
            m_RecommendationReview.Update($"{m_RecommendationReviewId},{m_RecommendationReviewResult}");
        }

        private void ConductPreparationSurvey(string key)
        {
            Entity site = GetSelected();
            if (!m_Closure.IsLandfill(site) || key != LandfillKey(site))
            {
                m_PreparationFeedbackSite = site;
                m_PreparationMessage = "Select the landfill again before conducting its plat survey.";
                Mod.log.Info($"PLAT SURVEY REQUEST rejected: selected landfill differs ({site}).");
                return;
            }
            if (EntityManager.HasComponent<LandfillOutwardConstructionWork>(site) ||
                EntityManager.HasComponent<LandfillRegradeWork>(site)) return;
            if (m_Preparation.PlatSurveyProgress > 0)
                return;
            if (m_Preparation.NeedsPreparationSurvey(site))
            {
                var setupTimer = System.Diagnostics.Stopwatch.StartNew();
                string surveyAction = "survey";
#if LANDFILL_PREPARATION_TRIAL
                if (World.GetExistingSystemManaged<LandfillPreparationTrial>()?.UsesTimedButton(site) == true)
                    surveyAction = "physical-survey";
#endif
                m_PreparationFeedbackSite = site;
                m_PreparationMessage = m_Preparation.Execute(site, surveyAction, 0);
                Mod.log.Info($"PLAT_SETUP site={site} ms={setupTimer.Elapsed.TotalMilliseconds:F1}");
                if (m_Preparation.NeedsPreparationSurvey(site))
                {
                    Mod.log.Info($"PLAT SURVEY REQUEST site={site} rejected: {m_PreparationMessage}");
                    return;
                }
            }
            bool queued = m_Preparation.QueuePlatSurvey(site);
            Mod.log.Info($"PLAT SURVEY REQUEST site={site} queued={queued} {m_Preparation.PlatSurveyMessage(site)}");
        }

        private void ChangePreparation(string key, string action, int value = 0)
        {
            Entity facility = GetSelected();
            if (!m_Closure.IsLandfill(facility) || key != LandfillKey(facility)) return;
            if (EntityManager.HasComponent<LandfillOutwardConstructionWork>(facility)) return;
            m_PreparationFeedbackSite = facility;
            m_PreparationMessage = m_Preparation.Execute(facility, action, value);
        }

        // Only the recommendation's preparation data follows a deselected site.
        // Never substitute the search owner for the target of a gameplay action.
        private Entity SearchOwnerOrSelection(Entity selected)
        {
            var owner = m_RecommendationSearchSite;
            if (owner == Entity.Null) return selected;
            if (!EntityManager.Exists(owner) || !m_Closure.IsLandfill(owner) ||
                (selected != owner && m_Closure.IsLandfill(selected)))
            {
                Mod.log.Info($"RECOMMEND_SEARCH cancelled owner={owner} selection={selected}");
                m_RecommendationSearchSite = Entity.Null;
                return selected;
            }
            return owner;
        }

        private void PublishPreparation(Entity selected)
        {
            TickLate();
            selected = SearchOwnerOrSelection(selected);
            m_SearchKey.Update(m_RecommendationSearchSite == Entity.Null ? "" : LandfillKey(m_RecommendationSearchSite));
            m_ParkPaused.Update(World.GetExistingSystemManaged<Game.Simulation.SimulationSystem>().selectedSpeed == 0);
            m_Preparation.UpdatePlatSurvey();
            m_Preparation.CheckRepairedBank();
            UpdateGradingDraftSave();
            if(m_RecommendationTrace==120) Mod.log.Info($"RECOMMEND_UI publishing site={selected}");
            UpdateEngineerSurveyCheck(selected);
            PublishRecommendationReview(selected);
            bool managementOpen = LandfillManagementController.IsOpen;
            bool showGradingData = managementOpen || selected != Entity.Null && selected == m_RecommendationSearchSite;
            string councilBlocker="";
            m_RegradePanel.Update(managementOpen ? m_Preparation.ReadRegradeState(selected,out councilBlocker) : "");
            m_CouncilBlocker.Update(councilBlocker);
            m_RegradeFeedback.Update(managementOpen ? m_Preparation.RegradeResult(selected) : "");
            m_DevelopmentGradeResetProgress.Update(managementOpen && Mod.CurrentSettings?.ShowDevelopmentTab == true
                ? m_Preparation.ReadOriginalGradeResetProgress(selected) : 0);
            m_DevelopmentGradeResetBlocker.Update(managementOpen && Mod.CurrentSettings?.ShowDevelopmentTab == true
                ? m_Preparation.ReadDevelopmentGradeResetBlocker(selected) : "");
            m_PreparationData.Update(showGradingData ? m_Preparation.ReadPanel(selected) : "");
            string plan = showGradingData || m_Preparation.HasGradingDraft(selected) ? m_Preparation.ReadGradingDraft(selected) : "";
            string draft = showGradingData ? plan : "";
            // The native landfill card needs the exact plan identity even with Management closed.
            m_GradingDraft.Update(plan);
            if (m_CornerFinishSite != selected || m_CornerFinishDraft != draft)
            {
                m_CornerFinishSite = selected;
                m_CornerFinishDraft = draft;
                m_GradingCornerFinish.Update(m_Preparation.ReadCornerFinish(selected, draft));
                m_PlayerOutwardTopsoil.Update(m_Preparation.PlayerOutwardCellCount(selected) > 0
                    ? m_Preparation.ReadGradingTopsoil(selected) : "");
            }
            string liveSurvey = m_Preparation.ReadLivePlatSurvey(selected);
            bool approved = liveSurvey.Length == 0 && LandfillPreparationSystem.IsApprovedGradingDraft(plan);
            m_GradingPlanApproved.Update(approved);
            m_GradingProfiles.Update(draft.Length != 0 ? m_Preparation.ReadCurrentPlatProfiles(selected, draft) : "");
            m_GradingTerrain.Update(m_Preparation.ReadGradingTerrain(selected, draft));
            m_LivePlatSurvey.Update(showGradingData ? liveSurvey : "");
            m_PlatFeatures.Update(m_Preparation.ReadPlatSurvey(selected, draft));
            m_PlatProgress.Update(m_Preparation.PlatSurveyProgress);
            m_FarmReview.Update(m_Preparation.FarmOffer(selected));
            m_PlatSurveyFeedback.Update(m_Preparation.PlatSurveyMessage(selected));
            if (!m_PreviewOnly) m_DraftSaveStatus.Update(selected == m_DraftSaveSite ? $"{m_DraftSaveId},{m_DraftSaveProgress}" : "");
            bool physicalWork = false;
            bool canBeginTimed = false;
            bool physicalPreview = false;
            bool editorEarthwork = false;
#if LANDFILL_PREPARATION_TRIAL
            var trial = World.GetExistingSystemManaged<LandfillPreparationTrial>();
            physicalWork = trial?.TimedButtonRunning(selected) == true;
            physicalPreview = trial?.UsesTimedButton(selected) == true;
            editorEarthwork = trial?.OffersEditorEarthwork(selected) == true;
            canBeginTimed = physicalPreview && !physicalWork &&
                m_Preparation.HasGradingDraft(selected) && selected != m_EngineerCheckSite;
            string timedStatus = trial?.UsesTimedButton(selected) == true ? trial.TimedButtonStatus : "";
#else
            string timedStatus = "";
#endif
            m_PhysicalGradingPreview.Update(physicalPreview);
            m_EditorEarthwork.Update(editorEarthwork);
            m_TimedPreparationAvailable.Update(canBeginTimed);
            m_PlayerOutwardWorking.Update(EntityManager.HasComponent<LandfillOutwardConstructionWork>(selected));
            m_GradingReadyForCapping.Update(HasGradingReadyForCapping(selected));
            m_PreparationAllowsCover.Update(!physicalWork &&
                (m_Preparation.CanStartCover(selected) || (approved && (m_Preparation.CanApproveExistingGrade(selected) ||
                    World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>()?.CanBegin(selected) == true))) &&
                (selected == Entity.Null || selected != m_EngineerCheckSite));
            m_PreparationAllowsDevelopmentCover.Update(m_Preparation.CanStartDevelopmentCover(selected) &&
                (selected == Entity.Null || selected != m_EngineerCheckSite));
            if (selected != Entity.Null && selected == m_PreparationFeedbackSite &&
                !EntityManager.HasComponent<LandfillPreparationDraft>(selected) &&
                (m_PreparationMessage?.StartsWith("Construction plan saved.") == true ||
                 m_PreparationMessage?.StartsWith("Grading draft saved.") == true))
                m_PreparationMessage = m_Preparation.RegradeResult(selected);
            string feedback = selected == m_PreparationFeedbackSite ? m_PreparationMessage : "";
            var playerConstruction = World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>();
            m_PreparationWorkTimers.Update(managementOpen ? playerConstruction?.WorkTimers(selected) ?? "" : "");
            m_BoundaryPrompt.Update(selected != Entity.Null && selected == GetSelected() ? playerConstruction?.BoundaryPrompt(selected) ?? "" : "");
            string construction = playerConstruction?.Status(selected);
            bool showingDraftRejection = selected == m_DraftSaveSite && m_DraftSaveProgress == -1;
            if (!showingDraftRejection && !string.IsNullOrEmpty(construction)) feedback = construction;
            m_PreparationFeedback.Update(feedback.Length != 0 ? feedback : timedStatus);
            if(m_RecommendationTrace>0){
                if(m_RecommendationTrace==120 || m_RecommendationTrace==119 || m_RecommendationTrace==90 || m_RecommendationTrace==1)
                    Mod.log.Info($"RECOMMEND_UI complete tick={121-m_RecommendationTrace} site={selected} draftChars={draft.Length} stamp={EntityManager.HasComponent<LandfillRecommendedGradeStamp>(selected)}");
                --m_RecommendationTrace;
            }
        }

        private void EndSoilPreview(List<LandfillGradingTopsoil> soil = null, string issue = null)
        {
            var rows = new List<string>();
            if (soil != null)
                foreach (var line in soil) rows.Add(FormattableString.Invariant($"[{line.Location},{line.Volume:R}]"));
            string result = $"[{m_DraftSaveId},{(soil == null ? "null" : "[" + string.Join(",", rows) + "]")}]";
            if (soil == null && !string.IsNullOrWhiteSpace(issue))
                result = result.TrimEnd(']') + ",\"" + issue.Replace("\\", " ").Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ').Replace('\t',' ') + "\"]";
            m_SoilPreview.Update(result);
            Mod.log.Info($"GRADING_SOIL_PREVIEW site={m_DraftSaveSite} result={result}");
            m_PlayerOutwardFit = null;
            m_ShoulderReview = null;
            m_DraftSaveRequest = m_DraftSaveEarthwork = m_DraftSaveTopsoil = m_DraftSaveCornerFinish = null;
            (m_DraftSaveSite, m_DraftSaveId, m_DraftSaveProgress) = m_PreviousSave;
            m_PreviewOnly = false;
        }

        private void PreviewGradingSoil(string siteKey, string request, int id)
        {
            if (m_PreviewOnly) EndSoilPreview();
            Entity facility = GetSelected();
            if (m_DraftSaveRequest != null || !m_Closure.IsLandfill(facility) || siteKey != LandfillKey(facility) ||
                m_EngineerCheckSite == facility || EntityManager.HasComponent<LandfillOutwardConstructionWork>(facility) ||
                EntityManager.HasComponent<LandfillRegradeWork>(facility))
            {
                m_SoilPreview.Update($"[{id},null]");
                return;
            }
            m_PreviousSave = (m_DraftSaveSite, m_DraftSaveId, m_DraftSaveProgress);
            QueueGradingDraftSave(siteKey, request, id);
            m_PreviewOnly = m_DraftSaveRequest != null;
        }

        private void QueueGradingDraftSave(string siteKey, string request, int id)
        {
            if (m_PreviewOnly) EndSoilPreview();
            Entity facility = SearchOwnerOrSelection(GetSelected());
            if (m_DraftSaveRequest != null || !m_Closure.IsLandfill(facility) || siteKey != LandfillKey(facility)) return;
            if (facility == m_RecommendationSearchSite)
                Mod.log.Info($"RECOMMEND_SEARCH draft owner={facility} selected={GetSelected()} open={LandfillManagementController.IsOpen}");
            if (EntityManager.HasComponent<LandfillOutwardConstructionWork>(facility) ||
                EntityManager.HasComponent<LandfillRegradeWork>(facility))
            {
                m_DraftSaveSite = m_PreparationFeedbackSite = facility;
                m_DraftSaveId = id;
                m_DraftSaveProgress = -1;
                m_PreparationMessage = "Abort the active grading work before saving different choices.";
                return;
            }
            if (m_EngineerCheckSite == facility)
            {
                m_DraftSaveSite = m_PreparationFeedbackSite = facility;
                m_DraftSaveId = id;
                m_DraftSaveProgress = -1;
                m_PreparationMessage = "The engineers are validating this draft. Wait for their review to finish before saving changes.";
                return;
            }
            m_DraftSaveSite = facility;
            m_DraftSaveId = id;
            m_DraftSaveProgress = 10;
            m_DraftSaveMaxStep = 0;
            m_ShoulderReview = null;
            m_DraftSaveDeadline = UnityEngine.Time.realtimeSinceStartup + 15f;
            int packet = request.IndexOf('\n');
            m_DraftSaveEarthwork = packet < 0 ? null : request.Substring(packet + 1);
            m_DraftSaveRequest = packet < 0 ? request : request.Substring(0, packet);
            int finish = m_DraftSaveRequest.IndexOf('^');
            m_DraftSaveCornerFinish = finish < 0 ? null : m_DraftSaveRequest.Substring(finish + 1);
            if (finish >= 0) m_DraftSaveRequest = m_DraftSaveRequest.Substring(0, finish);
            int topsoil = m_DraftSaveRequest.IndexOf('#');
            m_DraftSaveTopsoil = topsoil < 0 ? null : m_DraftSaveRequest.Substring(topsoil + 1);
            if (topsoil >= 0) m_DraftSaveRequest = m_DraftSaveRequest.Substring(0, topsoil);
        }

#if LANDFILL_PREPARATION_TRIAL
        internal bool QueueSecondSiteDraft(Entity site, string request)
        {
            if (GetSelected() != site || m_DraftSaveRequest != null || m_EngineerCheckSite == site) return false;
            QueueGradingDraftSave(LandfillKey(site), request, 1);
            return m_DraftSaveRequest != null && m_DraftSaveSite == site;
        }
#endif

        private void UpdateGradingDraftSave()
        {
            if (m_DraftSaveRequest == null) return;
            var timer = Stopwatch.StartNew();
            if (m_DraftSaveProgress == 10)
            {
                if (UnityEngine.Time.realtimeSinceStartup >= m_DraftSaveDeadline)
                {
                    FinishDraftSave(false, "Saving the grading draft timed out. Retry saving the draft.", timer);
                    return;
                }
                if (m_Preparation.TryPrepareGradingDraft(m_DraftSaveSite, m_DraftSaveRequest, out var draft, out var mounds,
                    out var subsections, out var message))
                {
                    if (m_Preparation.TryRead(m_DraftSaveSite, out var recorded) &&
                        (recorded.Phase == PreparationPhase.Ready || recorded.Phase == PreparationPhase.Committed) &&
                        m_Preparation.PlayerOutwardCellCount(m_DraftSaveSite) > 0)
                    {
                        FinishDraftSave(false, "Use Regrade landfill before changing completed construction.", timer);
                        return;
                    }
                    string frontageIssue = m_Preparation.CurrentFrontageGradeIssue(m_DraftSaveSite, draft);
                    if (frontageIssue.Length > 0)
                    {
                        FinishDraftSave(false, frontageIssue, timer);
                        return;
                    }
                    bool trialConstruction = false;
#if LANDFILL_PREPARATION_TRIAL
                    var outward = World.GetExistingSystemManaged<LandfillPreparationTrial>();
                    trialConstruction = outward?.UsesTimedButton(m_DraftSaveSite) == true;
                    if (outward != null && outward.OffersAutomaticOutwardGrade(m_DraftSaveSite))
                    {
                        string fit = outward.PrepareAutomaticOutwardGrade(draft, out m_DraftSaveTopsoil, out m_DraftSaveCornerFinish);
                        if (fit.Length != 0)
                        {
                            FinishDraftSave(false, fit, timer);
                            return;
                        }
                    }
#endif
                    LandfillPreparationSystem.PlayerOutwardPlan connected = null;
                    LandfillOutwardGradeCell[] interiorCells = null;
                    List<LandfillGradingTopsoil> topsoil;
                    List<LandfillCornerFinish> cornerFinish;
                    if (!trialConstruction && m_DraftSaveEarthwork == null && subsections == null && mounds.Length == 0 &&
                        m_Preparation.UsesPlayerOutwardFit(m_DraftSaveSite, draft, out int node))
                    {
                        if (m_PlayerOutwardFit == null)
                        {
                            m_PlayerOutwardFit = m_Preparation.CalculatePlayerOutwardPlan(m_DraftSaveSite, draft, node);
                            return;
                        }
                        if (!m_PlayerOutwardFit.IsCompleted) return;
                        if (m_PlayerOutwardFit.IsFaulted || m_PlayerOutwardFit.IsCanceled)
                        {
                            if (m_PlayerOutwardFit.Exception != null) Mod.log.Info(m_PlayerOutwardFit.Exception.ToString());
                            FinishDraftSave(false, "Engineers could not calculate the connected outward grade. Conduct a new survey and retry.", timer);
                            return;
                        }
                        connected = m_PlayerOutwardFit.GetAwaiter().GetResult();
                        // The recommendation requested an adjoining pair. A fallback with
                        // two separate shoulders is still valid for a manual selection.
                        if (m_DraftSaveSite == m_RecommendationSearchSite && connected.Error == null &&
                            connected.Finish.Shortened)
                        {
                            FinishDraftSave(false, $"Corner {node + 1} would split these shoulders. Checking another slope.", timer);
                            return;
                        }
                        message = m_Preparation.ReviewPlayerOutwardPlan(m_DraftSaveSite, draft, connected, out bool tryUnchangedCorner);
                        if (tryUnchangedCorner)
                        {
                            Mod.log.Info($"OUTWARD_FULL_CORNER_REJECTED node={node + 1} reason={message}");
                            m_PlayerOutwardFit = m_Preparation.CalculatePlayerOutwardPlan(m_DraftSaveSite, draft, node, preserveCorner: true);
                            return;
                        }
                        if (message.Length != 0)
                        {
                            FinishDraftSave(false, message, timer);
                            return;
                        }
                        topsoil = new List<LandfillGradingTopsoil>(connected.Soil);
                        cornerFinish = new List<LandfillCornerFinish> { connected.Finish };
                    }
                    else if (!LandfillGradingTopsoil.TryRead(m_DraftSaveTopsoil, draft, out topsoil))
                    {
                        FinishDraftSave(false, "The grading topsoil estimate does not match this draft. Reopen the survey and try again.", timer);
                        return;
                    }
                    else if (!m_Preparation.TryPrepareCornerFinish(m_DraftSaveSite, draft, m_DraftSaveCornerFinish, out cornerFinish))
                    {
                        FinishDraftSave(false, "The corner surface or fence does not match the saved plan. Review the survey and try again.", timer);
                        return;
                    }
                    if (!trialConstruction && connected == null && !LandfillGradingTopsoil.MatchesExteriorCorners(topsoil, cornerFinish))
                    {
                        FinishDraftSave(false, "The soil quote includes a corner without a matching dirt surface. Recalculate the draft.", timer);
                        return;
                    }
                    if (m_DraftSaveEarthwork != null)
                    {
                        if (!trialConstruction && (m_DraftSaveEarthwork.StartsWith("independent-shoulders\n", StringComparison.Ordinal) ||
                            (m_DraftSaveEarthwork.StartsWith("mixed-shoulder\n", StringComparison.Ordinal) &&
                             LandfillPreparationSystem.IsSingleDirtShoulder(draft))))
                        {
                            message = subsections != null || topsoil?.Count > 0 || cornerFinish?.Count > 0
                                ? "Submit only measured cells for independent shoulders."
                                : m_Preparation.PrepareIndependentShoulders(m_ShoulderReview ??= new LandfillPreparationSystem.ShoulderReview(),
                                    m_DraftSaveSite, draft, mounds, m_DraftSaveEarthwork, out interiorCells, out cornerFinish, out topsoil);
                            if (message == null)
                            {
                                m_DraftSaveMaxStep = System.Math.Max(m_DraftSaveMaxStep, (float)timer.Elapsed.TotalMilliseconds);
                                return;
                            }
                        }
                        else if (!trialConstruction && m_DraftSaveEarthwork.StartsWith("shoulder-subsections\n", StringComparison.Ordinal))
                        {
                            message = m_DraftSaveEarthwork.Length > 120000 || topsoil?.Count > 0 || cornerFinish?.Count > 0
                                ? "Submit only the surveyed subsection cells."
                                : m_Preparation.PrepareSignedSubsections(m_DraftSaveSite, draft, mounds, subsections,
                                    m_DraftSaveEarthwork, out interiorCells, out cornerFinish, out topsoil);
                        }
                        else if (!trialConstruction && (m_DraftSaveEarthwork.StartsWith("interior\n", StringComparison.Ordinal) ||
                            m_DraftSaveEarthwork.StartsWith("mixed-shoulder\n", StringComparison.Ordinal)))
                        {
                            message = subsections != null || topsoil?.Count > 0 || cornerFinish?.Count > 0
                                ? "Submit the graded cells without separate material or fence geometry for this plan."
                                : m_Preparation.PrepareSignedGrade(m_DraftSaveSite, draft, mounds, m_DraftSaveEarthwork,
                                    out interiorCells, out cornerFinish, out topsoil);
                        }
                        else
                        {
#if LANDFILL_PREPARATION_TRIAL
                            var trial = World.GetExistingSystemManaged<LandfillPreparationTrial>();
                            message = trial?.StageEditorEarthwork(m_DraftSaveSite, m_DraftSaveRequest, draft, topsoil, m_DraftSaveEarthwork) ??
                                "The native grading preview is unavailable.";
#else
                            message = "The native grading preview is unavailable.";
#endif
                        }
                        if (message.Length != 0)
                        {
                            FinishDraftSave(false, message, timer);
                            return;
                        }
                    }
#if LANDFILL_PREPARATION_TRIAL
                    else World.GetExistingSystemManaged<LandfillPreparationTrial>()?.ClearEditorEarthwork(m_DraftSaveSite);
#endif
                    // Use the same reviewed cells and corner quantities, but never queue writes for a quote.
                    if (m_PreviewOnly) { EndSoilPreview(topsoil ?? new List<LandfillGradingTopsoil>()); return; }
                    var commands = World.GetOrCreateSystemManaged<EndFrameBarrier>().CreateCommandBuffer();
                    commands.AddComponent(m_DraftSaveSite, draft);
                    if (mounds.Length > 0 || LandfillPreparationSystem.UsesInteriorGrade(draft) || EntityManager.HasBuffer<LandfillGradingMound>(m_DraftSaveSite))
                    {
                        var buffer = EntityManager.HasBuffer<LandfillGradingMound>(m_DraftSaveSite)
                            ? commands.SetBuffer<LandfillGradingMound>(m_DraftSaveSite) : commands.AddBuffer<LandfillGradingMound>(m_DraftSaveSite);
                        foreach (var mound in mounds) buffer.Add(mound);
                    }
                    bool hasSubsections = EntityManager.HasBuffer<LandfillGradingSubsection>(m_DraftSaveSite);
                    if (subsections != null)
                    {
                        var buffer = hasSubsections ? commands.SetBuffer<LandfillGradingSubsection>(m_DraftSaveSite) :
                            commands.AddBuffer<LandfillGradingSubsection>(m_DraftSaveSite);
                        foreach (var section in subsections) buffer.Add(section);
                    }
                    else if (hasSubsections) commands.RemoveComponent<LandfillGradingSubsection>(m_DraftSaveSite);
                    bool hasTopsoil = EntityManager.HasBuffer<LandfillGradingTopsoil>(m_DraftSaveSite);
                    if (topsoil != null)
                    {
                        var buffer = hasTopsoil ? commands.SetBuffer<LandfillGradingTopsoil>(m_DraftSaveSite) :
                            commands.AddBuffer<LandfillGradingTopsoil>(m_DraftSaveSite);
                        foreach (var line in topsoil) buffer.Add(line);
                    }
                    else if (hasTopsoil) commands.RemoveComponent<LandfillGradingTopsoil>(m_DraftSaveSite);
                    bool hasCornerFinish = EntityManager.HasBuffer<LandfillCornerFinish>(m_DraftSaveSite);
                    if (cornerFinish != null)
                    {
                        var buffer = hasCornerFinish ? commands.SetBuffer<LandfillCornerFinish>(m_DraftSaveSite) :
                            commands.AddBuffer<LandfillCornerFinish>(m_DraftSaveSite);
                        foreach (var corner in cornerFinish) buffer.Add(corner);
                    }
                    else if (hasCornerFinish) commands.RemoveComponent<LandfillCornerFinish>(m_DraftSaveSite);
                    bool hasOutwardCells = EntityManager.HasBuffer<LandfillOutwardGradeCell>(m_DraftSaveSite);
                    var gradeCells = connected?.Cells ?? interiorCells;
                    if (gradeCells != null)
                    {
                        var buffer = hasOutwardCells ? commands.SetBuffer<LandfillOutwardGradeCell>(m_DraftSaveSite) :
                            commands.AddBuffer<LandfillOutwardGradeCell>(m_DraftSaveSite);
                        foreach (var cell in gradeCells) buffer.Add(cell);
                    }
                    else if (hasOutwardCells) commands.RemoveComponent<LandfillOutwardGradeCell>(m_DraftSaveSite);
                    bool hasOperations = EntityManager.HasBuffer<LandfillGradingOperation>(m_DraftSaveSite);
                    if (gradeCells != null)
                    {
                        var operations = hasOperations ? commands.SetBuffer<LandfillGradingOperation>(m_DraftSaveSite) :
                            commands.AddBuffer<LandfillGradingOperation>(m_DraftSaveSite);
                        foreach (var cell in gradeCells) operations.Add(new LandfillGradingOperation { Location = cell.Operation });
                    }
                    else if (hasOperations) commands.RemoveComponent<LandfillGradingOperation>(m_DraftSaveSite);
                    bool hadTop=EntityManager.HasBuffer<LandfillSpreadTop>(m_DraftSaveSite);
                    if(gradeCells!=null && Array.Exists(gradeCells,c=>c.SpreadTop!=0)){
                        var top=hadTop?commands.SetBuffer<LandfillSpreadTop>(m_DraftSaveSite):
                            commands.AddBuffer<LandfillSpreadTop>(m_DraftSaveSite);
                        foreach(var c in gradeCells)if(c.SpreadTop!=0)top.Add(new LandfillSpreadTop{Pixel=c.Pixel});
                        Mod.log.Info($"SPREAD_TOP samples={top.Length}");
                    }else if(hadTop)commands.RemoveComponent<LandfillSpreadTop>(m_DraftSaveSite);
                    m_PendingOutwardCells = gradeCells?.Length ?? 0;
                    Mod.log.Info($"GRADE_QUEUE site={m_DraftSaveSite} cells={m_PendingOutwardCells} corners={cornerFinish?.Count ?? 0}");
                    m_DraftSaveProgress = 75;
                    m_DraftSaveDeadline = UnityEngine.Time.realtimeSinceStartup + 2f;
                    m_DraftSaveMaxStep = System.Math.Max(m_DraftSaveMaxStep, (float)timer.Elapsed.TotalMilliseconds);
                }
                else FinishDraftSave(false, message, timer);
                return;
            }
            bool written = m_Preparation.ReadGradingDraft(m_DraftSaveSite) == m_DraftSaveRequest &&
                m_Preparation.PlayerOutwardCellCount(m_DraftSaveSite) == m_PendingOutwardCells;
            if (!written && UnityEngine.Time.realtimeSinceStartup < m_DraftSaveDeadline) return;
            if (written) m_CornerFinishDraft = null;
            if (written && (m_DraftSaveTopsoil != null || m_PendingOutwardCells > 0)) m_Preparation.ReadGradingTopsoil(m_DraftSaveSite, log: true);
            FinishDraftSave(written, written ? (m_PendingOutwardCells > 0
                ? "Construction plan saved. Use Save Game to keep it after reloading the city."
                : "Grading draft saved. Use Save Game to keep it after reloading the city.") :
                "The grading draft could not be saved. Reopen the current survey and try again.", timer);
        }

        private void FinishDraftSave(bool written, string message, Stopwatch timer)
        {
            if (m_PreviewOnly) { EndSoilPreview(null, message); return; }
            m_PlayerOutwardFit = null;
            m_PendingOutwardCells = 0;
#if LANDFILL_PREPARATION_TRIAL
            if (!written)
                World.GetExistingSystemManaged<LandfillPreparationTrial>()?.RecordAutomaticOutwardSaveFailure(m_DraftSaveSite, message);
#endif
            m_PreparationFeedbackSite = m_DraftSaveSite;
            m_PreparationMessage = message;
            m_DraftSaveProgress = written ? 100 : -1;
            if (written && m_DraftSaveSite == m_RecommendationSearchSite)
            {
                if (m_Preparation.ReadRecommendationObstacles(m_DraftSaveSite, out var obstacles))
                {
                    var stamp = new LandfillRecommendedGradeStamp
                    {
                        Draft = LandfillPreparationSystem.RecommendationHash(m_DraftSaveRequest),
                        Obstacles = obstacles
                    };
                    var queue=World.GetOrCreateSystemManaged<EndFrameBarrier>().CreateCommandBuffer();
                    if (EntityManager.HasComponent<LandfillRecommendedGradeStamp>(m_DraftSaveSite))
                        queue.SetComponent(m_DraftSaveSite, stamp);
                    else queue.AddComponent(m_DraftSaveSite, stamp);
                    Mod.log.Info($"RECOMMEND_STAMP queued site={m_DraftSaveSite} draft={stamp.Draft}");
                }
                m_RecommendationTrace=120;
                Notify(m_DraftSaveSite, LandfillNotice.RecommendedGradeReady);
            }
            m_ShoulderReview = null;
            m_DraftSaveRequest = null;
            m_DraftSaveEarthwork = null;
            m_DraftSaveTopsoil = null;
            m_DraftSaveCornerFinish = null;
            m_DraftSaveMaxStep = System.Math.Max(m_DraftSaveMaxStep, (float)timer.Elapsed.TotalMilliseconds);
            Mod.log.Info(FormattableString.Invariant($"GRADING DRAFT SAVE site={m_DraftSaveSite} written={written} maxUiStepMs={m_DraftSaveMaxStep:F2} {message}"));
        }

        private void ResetPreparationWork()
        {
            m_PreviewOnly = false;
            m_PlayerOutwardFit = null;
            m_PendingOutwardCells = 0;
            m_Preparation.ResetPlatSurvey();
            m_DraftSaveRequest = null;
            m_DraftSaveEarthwork = null;
            m_DraftSaveTopsoil = null;
            m_DraftSaveCornerFinish = null;
            m_CornerFinishDraft = null;
            m_EngineerCornerFinish = null;
            m_DraftSaveSite = m_PreparationFeedbackSite = m_RecommendationSearchSite = m_RecommendationReviewSite = Entity.Null;
            m_RecommendationReviewResult = "";
            m_EngineerCheckSite = Entity.Null;
            m_DraftSaveProgress = 0;
        }

        private bool HasGradingReadyForCapping(Entity site) =>
            m_Closure.GetPhase(site) == LandfillLifecyclePhase.Operating && !m_Surface.HasCappingPlan(site) &&
            m_Preparation.PlayerOutwardCellCount(site) > 0 && m_Preparation.TryRead(site, out var project) &&
            project.Phase == PreparationPhase.Ready && EntityManager.HasBuffer<LandfillGradeHistoryCell>(site);

        private string RequestEngineerSurveyCheck(Entity facility, bool fromNotice = false)
        {
            if (EntityManager.HasComponent<LandfillRegradeWork>(facility)) return "Finish or cancel the active regrading work first.";
            if (m_EngineerCheckSite != Entity.Null) return "Engineers are validating the plat survey.";
            if (m_DraftSaveRequest != null) return "Wait for the grading draft to finish saving.";
            if (m_Preparation.PlayerOutwardCellCount(facility) > 0 && m_Preparation.TryRead(facility, out var project))
            {
                if (project.Phase == PreparationPhase.Surveyed)
                {
                    string result = World.GetExistingSystemManaged<LandfillPlayerOutwardConstruction>().Begin(facility);
                    if (!EntityManager.HasComponent<LandfillOutwardConstructionWork>(facility))
                        Notify(facility, LandfillNotice.EngineeringBlocked, result);
                    return result;
                }
                if (HasGradingReadyForCapping(facility))
                {
                    m_Surface.StartCapping(facility, staged: true);
                    string status = m_Surface.CappingStatus(facility);
                    if (!m_Surface.HasCappingPlan(facility)) Notify(facility, LandfillNotice.EngineeringBlocked, status);
                    return status;
                }
            }
            bool physicalReview = false;
#if LANDFILL_PREPARATION_TRIAL
            physicalReview = World.GetExistingSystemManaged<LandfillPreparationTrial>()?.UsesTimedButton(facility) == true;
#endif
            string mismatch = m_Preparation.ValidateGradingSurveyForCover(facility, physicalReview);
            if (mismatch.Length != 0) return NotifyEngineerDiscrepancy(facility, mismatch);
            if (!m_Preparation.QueuePlatSurvey(facility, review: true, protectBelowSurfaces: physicalReview))
                return m_Preparation.PlatSurveyProgress > 0 ? "Wait for the current plat survey to finish." :
                    NotifyEngineerDiscrepancy(facility, m_Preparation.PlatSurveyMessage(facility));
            m_EngineerCheckSite = facility;
            m_EngineerRetryFromNotice = fromNotice;
            m_EngineerDraft = m_Preparation.ReadGradingDraft(facility);
            m_EngineerCornerFinish = m_Preparation.ReadCornerFinish(facility, m_EngineerDraft);
            m_PreparationFeedbackSite = facility;
            m_PreparationMessage = "Engineers are validating the plat survey.";
            m_Surface.ReadMaterials(facility);
            return m_PreparationMessage;
        }

        private void UpdateEngineerSurveyCheck(Entity selected)
        {
            if (m_EngineerCheckSite == Entity.Null || m_Preparation.PlatSurveyProgress > 0) return;
            Entity facility = m_EngineerCheckSite;
            m_EngineerCheckSite = Entity.Null;
            bool physicalReview = false;
#if LANDFILL_PREPARATION_TRIAL
            physicalReview = World.GetExistingSystemManaged<LandfillPreparationTrial>()?.UsesTimedButton(facility) == true;
#endif
            bool cancelled = !m_EngineerRetryFromNotice && selected != facility ||
                !m_Closure.IsLandfill(facility) || m_Surface.MaintenanceLocksWork;
            m_EngineerRetryFromNotice = false;
            string result = cancelled
                ? "Pre-capping was cancelled before the survey check finished."
                : m_Preparation.ValidateGradingSurveyForCover(facility, physicalReview);
            if (result.Length == 0 && m_Preparation.ReadGradingDraft(facility) != m_EngineerDraft)
                result = "The saved grading choices changed during validation.";
            if (result.Length == 0 && m_Preparation.ReadCornerFinish(facility, m_EngineerDraft) != m_EngineerCornerFinish)
                result = "The saved corner surface or fence changed during validation.";
            if (result.Length == 0) result = m_Preparation.PlatReviewResult ?? "The current site survey was unavailable.";
            bool timedWork = false;
            bool keepGrade = result.Length == 0 && m_Preparation.ApproveExistingGradeForCover(facility);
#if LANDFILL_PREPARATION_TRIAL
            if (result.Length == 0 && !keepGrade)
            {
                var trial = World.GetExistingSystemManaged<LandfillPreparationTrial>();
                timedWork = trial?.UsesTimedButton(facility) == true;
                if (timedWork) result = trial.BeginApprovedTimedPreparation(m_EngineerDraft);
            }
#endif
            if (result.Length != 0 && !cancelled) result = NotifyEngineerDiscrepancy(facility, result);
            m_PreparationFeedbackSite = facility;
            m_PreparationMessage = result;
            if (m_PhaseTarget == facility) m_PhaseResult = result;
            if (result.Length == 0 && !timedWork) m_Surface.StartCapping(facility, staged: true);
        }

        private static string EngineerDiscrepancy(string cause) =>
            cause == LandfillPreparationSystem.RatioDraftPreviewOnly ? cause :
                $"Engineers noticed a real-world survey discrepancy. {cause} Review the plat customization and try Pre-capping again.";

        private string NotifyEngineerDiscrepancy(Entity facility, string cause)
        {
            string result = EngineerDiscrepancy(cause);
            Notify(facility, LandfillNotice.EngineeringBlocked, result);
            return result;
        }
    }
}
