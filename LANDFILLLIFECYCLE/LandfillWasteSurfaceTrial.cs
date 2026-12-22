#if LANDFILL_PREPARATION_TRIAL
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Colossal.IO.AssetDatabase;
using Game.Areas;
using Game.Common;
using Game.Prefabs;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UTime = UnityEngine.Time;

namespace LANDFILLLIFECYCLE
{
    public sealed partial class LandfillPreparationTrial
    {
        private bool m_WastePreview;
        private GameObject m_WasteObject;
        private Mesh m_WasteMesh;
        private Material m_WasteMaterial;
        private Texture2D m_WasteFallback;
        private TextureAsset m_WasteAlbedo;
        private Entity m_WasteArea;
        private string[] m_WasteProtected;

        private void StartWasteSurface()
        {
            Require(m_Simulation.selectedSpeed == 0, "The disposable city must be paused for the surface preview.");
            var surface = World.GetExistingSystemManaged<LandfillSurfacePrototype>();
            surface.ReadGradingPolygon(m_Facility, out m_WasteArea);
            m_Before = ReadBasePatch();
            m_WasteProtected = ReadWasteProtected();
            File.WriteAllLines(Output("site-before.txt"), m_WasteProtected);

            // Edge 9 crossing and bearing from the measured SouthMountainT nearest-crest profile.
            var rim = new float2(-45.1285f, -1719.039f);
            float2 outward = math.normalize(new float2(-44.92435f, -1703.79f) - rim);
            const float halfWidth = 4f, insideRun = 16f, outsideRun = 15.25f;
            var ribbon = BuildWasteRibbon(rim, outward, halfWidth, insideRun, outsideRun, true);
            FocusWasteRibbon(ribbon.Center);
            string result = m_Preparation.Execute(m_Facility, "survey", 0);
            Require(m_Preparation.TryRead(m_Facility, out var project) && project.Phase == PreparationPhase.Surveyed, result);
            File.WriteAllText(Output("surveyed-project.json"), m_Preparation.ReadPanel(m_Facility));
            Log($"WASTE_PREVIEW edge=9 width={2 * halfWidth:F2} insideSpan={insideRun:F2} outsideSpan={outsideRun:F2} insideSamples={ribbon.Inside} outsideSamples={ribbon.Outside} triangles={ribbon.Triangles} material={(m_WasteFallback == null ? "vanilla-lot albedo" : "custom trial texture")} shader={ribbon.Shader} texture={ribbon.Albedo} controls=Surveyed");
            m_CheckFrame = UTime.frameCount + 60;
            m_Step = Step.WasteReview;
        }

        private (Vector3 Center, int Inside, int Outside, int Triangles, string Shader, string Albedo)
            BuildWasteRibbon(float2 rim, float2 outward, float halfWidth, float insideRun, float outsideRun, bool previewLift)
        {
            float2 across = new float2(-outward.y, outward.x);
            var terrain = World.GetExistingSystemManaged<TerrainSystem>().GetHeightData(waitForPending: true);
            Require(terrain.isCreated, "Terrain is unavailable.");
            var nodes = EntityManager.GetBuffer<Node>(m_WasteArea, true);
            var triangles = EntityManager.GetBuffer<Triangle>(m_WasteArea, true);
            const int crossSteps = 8, lengthSteps = 32;
            var vertices = new Vector3[(crossSteps + 1) * (lengthSteps + 1)];
            var uv = new Vector2[vertices.Length];
            var indices = new List<int>(lengthSteps * crossSteps * 6);
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            var lot = prefabs.GetPrefab<LotPrefab>(EntityManager.GetComponentData<PrefabRef>(m_WasteArea));
            lot.TryGet(out RenderedArea rendered);
            if (m_Physical && prefabs.TryGetPrefab(new PrefabID(nameof(SurfacePrefab), PhysicalSurfacePrefab), out var surface) &&
                surface is SurfacePrefab && surface.TryGet(out RenderedArea nativeSurface) &&
                (nativeSurface.m_BaseColorMap != null || nativeSurface.m_Material != null))
                rendered = nativeSurface;
            float uvScale = rendered != null ? math.max(0.03f, rendered.m_UVScale) : 0.17f;
            int inside = 0, outside = 0;
            for (int row = 0; row <= lengthSteps; row++)
            {
                float run = math.lerp(-insideRun, outsideRun, (float)row / lengthSteps);
                for (int col = 0; col <= crossSteps; col++)
                {
                    float cross = math.lerp(-halfWidth, halfWidth, (float)col / crossSteps);
                    float2 point = rim + outward * run + across * cross;
                    var sample = new float3(point.x, 0f, point.y);
                    bool within = AreaUtils.IntersectArea(sample, 0.05f, nodes, triangles);
                    if (run < -0.75f)
                    {
                        Require(within, "The surveyed inner end no longer lies in the original lot.");
                        inside++;
                    }
                    else if (run > 0.75f)
                    {
                        Require(!within, "The surveyed outward end no longer lies outside the original lot.");
                        outside++;
                    }
                    sample.y = TerrainUtils.SampleHeight(ref terrain, sample);
                    Require(math.isfinite(sample.y), "A slope texture sample has no ground height.");
                    // Keep the ribbon close to the ground and below the standing fence. Fade the lift at the toe.
                    float lift = previewLift && run > 0 ? 0.45f * math.sin(math.PI * math.saturate(run / outsideRun)) : 0f;
                    sample.y += 0.16f + lift;
                    int index = row * (crossSteps + 1) + col;
                    vertices[index] = sample;
                    uv[index] = new Vector2(point.x, point.y) * uvScale;
                    if (row == 0 || col == 0) continue;
                    int previousRow = index - crossSteps - 1;
                    indices.AddRange(new[] { previousRow - 1, previousRow, index, previousRow - 1, index, index - 1 });
                }
            }

            m_WasteMesh = new Mesh { name = "Landfill exposed waste preview" };
            m_WasteMesh.vertices = vertices;
            m_WasteMesh.uv = uv;
            m_WasteMesh.SetTriangles(indices, 0);
            m_WasteMesh.RecalculateNormals();
            m_WasteMesh.RecalculateBounds();
            var shader = Shader.Find("HDRP/Lit");
            if (shader == null || !shader.isSupported) shader = Shader.Find("HDRP/Unlit");
            Require(shader != null && shader.isSupported, "No compatible HDRP material is available.");
            m_WasteMaterial = new Material(shader) { name = "Landfill exposed waste preview" };
            Texture albedo = ReadWasteAlbedo(rendered);
            if (albedo == null) albedo = m_WasteFallback = MakeWasteTexture();
            string map = m_WasteMaterial.HasProperty("_BaseColorMap") ? "_BaseColorMap" : "_UnlitColorMap";
            Require(m_WasteMaterial.HasProperty(map), "The preview material has no texture map property.");
            m_WasteMaterial.SetTexture(map, albedo);
            if (m_WasteMaterial.HasProperty("_Smoothness")) m_WasteMaterial.SetFloat("_Smoothness", 0.14f);
            m_WasteObject = new GameObject("Landfill waste surface visual only") { hideFlags = HideFlags.DontSave };
            m_WasteObject.AddComponent<MeshFilter>().sharedMesh = m_WasteMesh;
            var renderer = m_WasteObject.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = m_WasteMaterial;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            return (vertices[vertices.Length / 2], inside, outside, indices.Count / 3, shader.name, albedo.name);
        }

        private void FocusWasteRibbon(Vector3 center)
        {
            var tool = World.GetExistingSystemManaged<ToolSystem>();
            tool.selected = m_Facility;
            var camera = World.GetExistingSystemManaged<CameraUpdateSystem>().gamePlayController;
            if (camera != null)
            {
                camera.pivot = center;
                camera.rotation = new Vector3(63f, 155f, 0f);
                camera.zoom = 62f;
            }
            LandfillManagementController.OpenTab("Pre-capping");
        }

        private void VerifyWasteSurface()
        {
            var renderer = m_WasteObject.GetComponent<MeshRenderer>();
            Require(renderer.isVisible, "The scene renderer did not see the surface mesh.");
            Require(ReadBasePatch().SequenceEqual(m_Before), "Native base terrain changed during the visual preview.");
            var after = ReadWasteProtected();
            Require(after.SequenceEqual(m_WasteProtected), "Lot outline, storage, or owned lanes changed during the visual preview.");
            File.WriteAllLines(Output("site-after.txt"), after);
            Log($"WASTE_VERIFIED visible=True baseExact=True geometryExact=True storageExact=True lanesExact=True");
            m_Step = Step.Off;
        }

        private Texture ReadWasteAlbedo(RenderedArea rendered)
        {
            if (rendered == null) return null;
            if (rendered.m_BaseColorMap != null)
            {
                TextureAsset asset = rendered.m_BaseColorMap;
                if (asset != null)
                {
                    var texture = asset.Load();
                    m_WasteAlbedo = asset;
                    if (texture != null) return texture;
                }
            }
            return rendered.m_Material != null && rendered.m_Material.HasProperty("_BaseColorMap")
                ? rendered.m_Material.GetTexture("_BaseColorMap") : null;
        }

        private static Texture2D MakeWasteTexture()
        {
            const int size = 128;
            var random = new System.Random(29);
            var pixels = new Color32[size * size];
            for (int i = 0; i < pixels.Length; i++)
            {
                int gray = random.Next(37, 96);
                pixels[i] = new Color32((byte)(gray + 10), (byte)(gray + 5), (byte)gray, 255);
            }
            var scraps = new[] { new Color32(148, 139, 123, 255), new Color32(194, 188, 174, 255),
                new Color32(125, 88, 66, 255), new Color32(74, 87, 86, 255) };
            for (int i = 0; i < 1250; i++)
            {
                int x = random.Next(size), y = random.Next(size), width = random.Next(1, 6), height = random.Next(1, 3);
                Color32 scrap = scraps[random.Next(scraps.Length)];
                for (int dy = 0; dy < height; dy++)
                for (int dx = 0; dx < width; dx++) pixels[((y + dy) % size) * size + (x + dx + dy) % size] = scrap;
            }
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true)
            { name = "Exposed waste trial albedo", wrapMode = TextureWrapMode.Repeat, anisoLevel = 4 };
            texture.SetPixels32(pixels);
            texture.Apply(updateMipmaps: true, makeNoLongerReadable: true);
            return texture;
        }

        private string[] ReadWasteProtected()
        {
            var result = new List<string>();
            var prefabs = World.GetExistingSystemManaged<PrefabSystem>();
            var geometry = EntityManager.GetComponentData<Geometry>(m_WasteArea);
            var storage = EntityManager.GetComponentData<Storage>(m_WasteArea);
            var prefab = EntityManager.GetComponentData<PrefabRef>(m_WasteArea).m_Prefab;
            int capacity = AreaUtils.CalculateStorageCapacity(geometry, EntityManager.GetComponentData<StorageAreaData>(prefab));
            result.Add($"storage={storage.m_Amount} capacity={capacity}");
            foreach (var node in EntityManager.GetBuffer<Node>(m_WasteArea, true))
                result.Add(FormattableString.Invariant($"node={node.m_Position.x:R},{node.m_Position.y:R},{node.m_Position.z:R}|{node.m_Elevation:R}"));
            foreach (var item in EntityManager.GetBuffer<Game.Net.SubLane>(m_WasteArea, true))
            {
                Entity lane = item.m_SubLane;
                Require(EntityManager.GetComponentData<Owner>(lane).m_Owner == m_WasteArea &&
                    !EntityManager.HasComponent<Deleted>(lane), "The preview lot has an invalid owned lane.");
                var curve = EntityManager.GetComponentData<Game.Net.Curve>(lane).m_Bezier;
                string name = prefabs.GetPrefab<PrefabBase>(EntityManager.GetComponentData<PrefabRef>(lane)).name;
                result.Add($"lane={lane}|{name}|{item.m_PathMethods}|{curve.a}|{curve.b}|{curve.c}|{curve.d}");
            }
            return result.ToArray();
        }

        protected override void OnDestroy()
        {
            ClearWasteSurface();
            base.OnDestroy();
        }

        private void ClearWasteSurface()
        {
            if (m_WasteObject != null) UnityEngine.Object.Destroy(m_WasteObject);
            if (m_WasteMesh != null) UnityEngine.Object.Destroy(m_WasteMesh);
            if (m_WasteMaterial != null) UnityEngine.Object.Destroy(m_WasteMaterial);
            if (m_WasteFallback != null) UnityEngine.Object.Destroy(m_WasteFallback);
            m_WasteAlbedo?.Unload();
            m_WasteAlbedo = null;
        }
    }
}
#endif
