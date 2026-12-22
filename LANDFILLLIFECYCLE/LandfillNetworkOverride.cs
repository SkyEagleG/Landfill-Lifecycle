using System.Collections.Generic;
using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Notifications;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
namespace LANDFILLLIFECYCLE {
 public sealed partial class LandfillNetworkOverride : GameSystemBase {
    Entity facility;
    ToolSystem tools;
    LandfillClosureSystem closure;
    EntityQuery errors;
    readonly List<Entity> waived=new List<Entity>();
    readonly HashSet<Entity> targets=new HashSet<Entity>();
    internal int ActiveSiteIndex => EnabledFor(facility) ? facility.Index : -1;
    internal bool EnabledFor(Entity e)=>e!=Entity.Null&&e==facility&&Mod.CurrentSettings?.EnableLandfillMaintenance==true;
    internal void Toggle(Entity site){bool off=EnabledFor(site);ResetOverride();if(!off)facility=site;}
    internal void ResetOverride(){Restore();facility=Entity.Null;}
    protected override void OnCreate(){
        base.OnCreate();
        tools=World.GetOrCreateSystemManaged<ToolSystem>();
        closure=World.GetOrCreateSystemManaged<LandfillClosureSystem>();
        errors=GetEntityQuery(ComponentType.ReadOnly<Error>(),ComponentType.Exclude<Deleted>());
    }
    protected override void OnGamePreload(Purpose purpose,GameMode mode){
        base.OnGamePreload(purpose,mode);waived.Clear();facility=Entity.Null;
    }
    bool Owned(Entity e){
        var m=EntityManager;
        if(!m.Exists(e)||m.HasComponent<Deleted>(e)||m.HasComponent<Temp>(e))return false;
        if(m.HasComponent<LandfillTestCover>(e))return m.GetComponentData<LandfillTestCover>(e).Facility==facility;
        if(m.HasComponent<LandfillExteriorCover>(e))return m.GetComponentData<LandfillExteriorCover>(e).Facility==facility;
        return m.HasComponent<Game.Areas.Storage>(e)&&m.HasComponent<Game.Areas.Area>(e)&&
            m.HasComponent<Owner>(e)&&m.GetComponentData<Owner>(e).m_Owner==facility;
    }
    protected override void OnUpdate(){
        Restore();
        if(facility==Entity.Null)return;
        if(!EnabledFor(facility)||!EntityManager.Exists(facility)||!closure.IsLandfill(facility)){ResetOverride();return;}
        if(!(tools.activeTool is NetToolSystem)||errors.IsEmptyIgnoreFilter||
            World.GetExistingSystemManaged<LandfillParks514.Probe>()?.Busy==true)return;
        var m=EntityManager;
        using var all=errors.ToEntityArray(Allocator.Temp);
        targets.Clear();
        foreach(var e in all){
            if(Owned(e))continue;
            if(!m.HasComponent<Temp>(e)||!(m.HasComponent<Game.Net.Edge>(e)||m.HasComponent<Game.Net.Node>(e))||
                !m.HasBuffer<IconElement>(e))return;
            var temp=m.GetComponentData<Temp>(e);
            if(temp.m_Original!=Entity.Null||(temp.m_Flags&TempFlags.Create)==0||
               (temp.m_Flags&(TempFlags.Delete|TempFlags.Cancel|TempFlags.Upgrade|TempFlags.Replace))!=0)return;
            bool recognized=false;
            foreach(var row in m.GetBuffer<IconElement>(e,true)){
                var icon=row.m_Icon;
                if(!m.HasComponent<Icon>(icon)||m.HasComponent<Deleted>(icon)||m.GetComponentData<Icon>(icon).m_Priority!=IconPriority.Error)continue;
                if(!m.HasComponent<Temp>(icon)||!m.HasComponent<PrefabRef>(icon)||!m.HasComponent<Target>(icon))return;
                var prefab=m.GetComponentData<PrefabRef>(icon).m_Prefab;
                var target=m.GetComponentData<Target>(icon).m_Target;
                if(!m.HasComponent<ToolErrorData>(prefab)||m.GetComponentData<ToolErrorData>(prefab).m_Error!=ErrorType.OverlapExisting||!Owned(target))return;
                targets.Add(target);recognized=true;
            }
            if(!recognized)return;
        }
        if(targets.Count==0)return;
        foreach(var e in all)if(Owned(e)){
            if(!targets.Contains(e))return;
            if(m.HasBuffer<IconElement>(e))foreach(var row in m.GetBuffer<IconElement>(e,true))
                if(m.HasComponent<Icon>(row.m_Icon)&&!m.HasComponent<Deleted>(row.m_Icon)&&m.GetComponentData<Icon>(row.m_Icon).m_Priority==IconPriority.Error)return;
        }
        foreach(var e in all){waived.Add(e);m.RemoveComponent<Error>(e);}
    }
    internal void Restore(){
        foreach(var e in waived)if(EntityManager.Exists(e)&&!EntityManager.HasComponent<Deleted>(e)&&!EntityManager.HasComponent<Error>(e))
            EntityManager.AddComponent<Error>(e);
        waived.Clear();
    }
 }
 public sealed partial class LandfillNetworkRestore : GameSystemBase {
    protected override void OnUpdate()=>World.GetExistingSystemManaged<LandfillNetworkOverride>()?.Restore();
 }
}