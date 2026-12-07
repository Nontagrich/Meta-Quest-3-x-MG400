using System.Collections.Generic;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace GemStore.Showcase.Editor
{
    /// <summary>
    /// Entrance side of the store (back wall, z = -2), kept deliberately sparse and symmetric:
    /// - back wall with a CLOSED double door of opaque frosted glass (nothing behind it can show) and a doorway collider;
    /// - one wall display case on each side of the door at 1.3 m, filled with decorative gems and rings on small
    ///   stands and lit by a warm light strip (plain renderers: not grabbable, not in the cart, not in the stock);
    /// - a matching pair of tall plants by the door, a sconce above each case, the chandelier, one gold-gradient
    ///   abstract art piece and the WELCOME doormat.
    ///
    /// Primitives and small procedural meshes only, shared store materials, static, no shadows, no lights.
    /// The walkway x = -1..1 stays free. Re-running replaces what it built before.
    /// </summary>
    public static class BoutiqueBackBuilder
    {
        private const string MaterialFolder = "Assets/_Project/Materials/Store";
        private const string MeshFolder = "Assets/_Project/Models/Boutique";

        private const float BackZ = -2.0f;   // inner face of the back wall
        private const float WallThickness = 0.1f;
        private const float RoomHalfWidth = 2.5f;
        private const float RoomHeight = 3.0f;
        private const float DoorHalfWidth = 0.95f; // inside of the walnut door posts
        private const float DoorHeight = 2.4f;

        // display cases, one each side of the door, centred on the wall segment between door post and side wall
        private const float CaseX = 1.85f, CaseY = 1.3f, CaseWidth = 0.6f, CaseHeight = 0.5f, CaseDepth = 0.2f;
        private const float PlantX = 1.3f;   // plants flank the door, clear of the cases


        private static readonly Color Gold = new Color(1f, 0.82f, 0.38f);

        private static Mesh lowSphere;
        private static Mesh lowCylinder;

        private const StaticEditorFlags StaticFlags = StaticEditorFlags.BatchingStatic | StaticEditorFlags.OccluderStatic | StaticEditorFlags.OccludeeStatic | StaticEditorFlags.ReflectionProbeStatic | StaticEditorFlags.ContributeGI;

        [MenuItem("GemStore/Build Boutique Back (wall, entrance, lounge)")]
        public static void Build()
        {
            Transform store = GameObject.Find("Store")?.transform;
            Transform shell = store != null ? store.Find("StoreShell") : null;
            Transform decor = store != null ? store.Find("Decor") : null;
            if (shell == null || decor == null)
            {
                Debug.LogError("GemStore: Store/StoreShell or Store/Decor not found. Run GemStore/Arrange Store first.");
                return;
            }

            GemInfoPanelBuilder.EnsureFolder(MeshFolder);
            lowSphere = GetOrCreateMesh("LowPoly_Sphere", BuildIcosahedron);
            lowCylinder = GetOrCreateMesh("LowPoly_Cylinder", () => BuildCylinder(12));
            Mesh pot = GetOrCreateMesh("Planter_Tall", BuildPlanter, true);
            Mesh blades = GetOrCreateMesh("Plant_Blades", BuildPlantBlades, true);
            Mesh gemRound = AssetDatabase.LoadAssetAtPath<Mesh>("Assets/_Project/Models/Gem_Round.asset");
            Mesh gemEmerald = AssetDatabase.LoadAssetAtPath<Mesh>("Assets/_Project/Models/Gem_Emerald.asset");
            Mesh ring = AssetDatabase.LoadAssetAtPath<Mesh>("Assets/_Project/Models/Decor/Torus_LowPoly.asset");

            Material wall = Load("Store_Wall");
            Material trim = Load("Store_Trim");
            Material walnut = Load("Store_Walnut");
            Material brass = Load("Store_Brass");
            Material floor = Load("Store_Floor");
            Material ceiling = Load("Store_Ceiling");
            Material velvet = Load("Store_Velvet");
            Material dark = Load("Store_DarkGrey");
            Material black = Load("Store_Screen");
            Material lamp = Load("Store_Light");
            Material warmStrip = Load("Store_LED");
            Material leaf = Load("Store_Leaf");
            Material glass = GetOrCreateGlass();
            Material art = GetOrCreateArtMaterial();
            Material[] gems = LoadGems("Gem_Blue", "Gem_Red", "Gem_Green", "Gem_Pink", "Gem_Yellow", "Gem_Purple", "Gem_White");

            RemoveUnusedMirrorMaterial();

            // ---- Room shell: back wall, open entrance, mall corridor (hidden with the shell in Mixed Reality) --------
            Transform back = Reset(shell, "Boutique_BackWall");
            float wallZ = BackZ - WallThickness * 0.5f;
            float fullHeight = RoomHeight + 0.1f;
            float sideWidth = RoomHalfWidth + 0.1f - (DoorHalfWidth + 0.1f);
            float sideCenter = DoorHalfWidth + 0.1f + sideWidth * 0.5f;
            Box(back, "Wall_Back_Left", new Vector3(-sideCenter, fullHeight * 0.5f, wallZ), new Vector3(sideWidth, fullHeight, WallThickness), wall, true);
            Box(back, "Wall_Back_Right", new Vector3(sideCenter, fullHeight * 0.5f, wallZ), new Vector3(sideWidth, fullHeight, WallThickness), wall, true);
            float lintel = fullHeight - (DoorHeight + 0.1f);
            Box(back, "Wall_Back_AboveDoor", new Vector3(0f, DoorHeight + 0.1f + lintel * 0.5f, wallZ), new Vector3(2f * (DoorHalfWidth + 0.1f), lintel, WallThickness), wall, true);
            float baseLength = RoomHalfWidth - (DoorHalfWidth + 0.1f);
            Box(back, "Baseboard_Left", new Vector3(-(DoorHalfWidth + 0.1f + baseLength * 0.5f), 0.06f, BackZ + 0.01f), new Vector3(baseLength, 0.12f, 0.02f), trim, false);
            Box(back, "Baseboard_Right", new Vector3(DoorHalfWidth + 0.1f + baseLength * 0.5f, 0.06f, BackZ + 0.01f), new Vector3(baseLength, 0.12f, 0.02f), trim, false);
            Box(back, "Crown_Back", new Vector3(0f, RoomHeight - 0.04f, BackZ + 0.015f), new Vector3(2f * RoomHalfWidth, 0.08f, 0.03f), trim, false);

            BuildClosedEntrance(back, brass, GetOrCreateFrostedGlass(), trim);

            // ---- Entrance-side dressing (hidden with the decoration in Mixed Reality) --------------------------------
            Transform lounge = Reset(decor, "Boutique_Lounge");
            BuildDoormat(lounge, dark, brass);
            for (int side = -1; side <= 1; side += 2)
            {
                string tag = side < 0 ? "Left" : "Right";
                BuildDisplayCase(lounge, "WallCase_" + tag, side * CaseX, walnut, brass, glass, warmStrip, velvet, gemRound, gemEmerald, ring, gems, side < 0 ? 0 : 3);
                BuildSconce(lounge, "Sconce_" + tag, new Vector3(side * CaseX, 1.95f, BackZ), brass, lamp);
                BuildPlant(lounge, "Plant_" + tag, new Vector3(side * PlantX, 0f, BackZ + 0.24f), pot, blades, black, brass, leaf, Load("Store_Soil"));
            }

            BuildChandelier(lounge, new Vector3(0f, RoomHeight, -1.05f), brass, lamp, gems[6]);
            BuildArt(lounge, "Art_GoldGradient", new Vector3(RoomHalfWidth, 1.55f, -1.0f), walnut, brass, art);

            int triangles = CountTriangles(back) + CountTriangles(lounge);
            var scene = EditorSceneManager.GetActiveScene();
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            Debug.Log($"GemStore: entrance side rebuilt ({triangles} triangles).");
        }

        // ------------------------------------------------------------------------------------------------------------
        // Entrance
        // ------------------------------------------------------------------------------------------------------------

        private static void BuildClosedEntrance(Transform parent, Material brass, Material frosted, Material trim)
        {
            // Closed double door in the opening: opaque frosted glass (softly lit, nothing behind it shows), thin brass
            // frames and tall pull handles on the shop side. A solid collider fills the doorway.
            Transform entrance = Group(parent, "Entrance");
            const float bar = 0.03f;
            float leafWidth = DoorHalfWidth;
            float z = BackZ - WallThickness * 0.5f;

            for (int side = -1; side <= 1; side += 2)
            {
                Transform leaf = Group(entrance, side < 0 ? "Door_Left" : "Door_Right");
                float cx = side * leafWidth * 0.5f;
                Box(leaf, "FrostedGlass", new Vector3(cx, DoorHeight * 0.5f, z), new Vector3(leafWidth - bar, DoorHeight - 0.02f, 0.012f), frosted, false); // tucked into the frame: no gaps
                Box(leaf, "Stile_Outer", new Vector3(side * (leafWidth - bar * 0.5f), DoorHeight * 0.5f, z), new Vector3(bar, DoorHeight, 0.04f), brass, false);
                Box(leaf, "Stile_Inner", new Vector3(side * bar * 0.5f, DoorHeight * 0.5f, z), new Vector3(bar, DoorHeight, 0.04f), brass, false);
                Box(leaf, "Rail_Top", new Vector3(cx, DoorHeight - bar * 0.5f, z), new Vector3(leafWidth, bar, 0.04f), brass, false);
                Box(leaf, "Rail_Bottom", new Vector3(cx, 0.05f, z), new Vector3(leafWidth, 0.1f, 0.04f), brass, false);
                MeshObject(leaf, "Handle", lowCylinder, new Vector3(side * 0.12f, 1.05f, z + 0.07f), new Vector3(0.025f, 0.6f, 0.025f), brass, true);
                Box(leaf, "Handle_PostTop", new Vector3(side * 0.12f, 1.3f, z + 0.045f), new Vector3(0.02f, 0.02f, 0.05f), brass, false);
                Box(leaf, "Handle_PostBottom", new Vector3(side * 0.12f, 0.8f, z + 0.045f), new Vector3(0.02f, 0.02f, 0.05f), brass, false);
            }

            Box(entrance, "Threshold", new Vector3(0f, 0.004f, BackZ - WallThickness * 0.5f), new Vector3(2f * (DoorHalfWidth + 0.1f), 0.008f, WallThickness + 0.06f), trim, false);

            var blocker = new GameObject("DoorBlocker");
            blocker.transform.SetParent(entrance, false);
            blocker.transform.localPosition = new Vector3(0f, DoorHeight * 0.5f, z);
            blocker.AddComponent<BoxCollider>().size = new Vector3(2f * DoorHalfWidth, DoorHeight, WallThickness + 0.02f);
            // Ignore Raycast: still stops the CharacterController, but interaction rays pass through it.
            blocker.layer = BlockerLayer;
            GameObjectUtility.SetStaticEditorFlags(blocker, StaticFlags);
        }

        private static void BuildDoormat(Transform parent, Material dark, Material brass)
        {
            Transform mat = Group(parent, "Doormat");
            Box(mat, "Mat", new Vector3(0f, 0.006f, BackZ + 0.42f), new Vector3(1.4f, 0.012f, 0.62f), dark, false);
            Box(mat, "Edge_Front", new Vector3(0f, 0.008f, BackZ + 0.12f), new Vector3(1.44f, 0.014f, 0.02f), brass, false);
            Box(mat, "Edge_Back", new Vector3(0f, 0.008f, BackZ + 0.72f), new Vector3(1.44f, 0.014f, 0.02f), brass, false);
            Text(mat, "Welcome", new Vector3(0f, 0.0135f, BackZ + 0.42f), Quaternion.Euler(90f, 180f, 0f), "WELCOME", new Vector2(1.3f, 0.25f), 1.3f, FontStyles.Bold, Gold);
        }

        // ------------------------------------------------------------------------------------------------------------
        // Display cases
        // ------------------------------------------------------------------------------------------------------------

        private static void BuildDisplayCase(Transform parent, string name, float x, Material walnut, Material brass, Material glass, Material strip,
            Material velvet, Mesh gemRound, Mesh gemEmerald, Mesh ring, Material[] gems, int gemOffset)
        {
            // Wall-mounted glass case. Everything inside is a plain renderer: decorative only.
            Transform group = Group(parent, name);
            const float frame = 0.03f;
            float bottom = CaseY - CaseHeight * 0.5f, top = CaseY + CaseHeight * 0.5f;
            float back = BackZ, front = BackZ + CaseDepth;
            float cz = (back + front) * 0.5f;

            Box(group, "BackPanel", new Vector3(x, CaseY, back + 0.01f), new Vector3(CaseWidth, CaseHeight, 0.02f), velvet, false);
            Box(group, "Base", new Vector3(x, bottom + frame * 0.5f, cz), new Vector3(CaseWidth, frame, CaseDepth), walnut, false);
            Box(group, "Top", new Vector3(x, top - frame * 0.5f, cz), new Vector3(CaseWidth, frame, CaseDepth), walnut, false);
            Box(group, "Side_L", new Vector3(x - CaseWidth * 0.5f + frame * 0.5f, CaseY, cz), new Vector3(frame, CaseHeight, CaseDepth), walnut, false);
            Box(group, "Side_R", new Vector3(x + CaseWidth * 0.5f - frame * 0.5f, CaseY, cz), new Vector3(frame, CaseHeight, CaseDepth), walnut, false);
            Box(group, "Trim_Bottom", new Vector3(x, bottom - 0.005f, front - 0.01f), new Vector3(CaseWidth + 0.01f, 0.01f, 0.02f), brass, false);
            Box(group, "Trim_Top", new Vector3(x, top + 0.005f, front - 0.01f), new Vector3(CaseWidth + 0.01f, 0.01f, 0.02f), brass, false);
            Box(group, "Front", new Vector3(x, CaseY, front - 0.004f), new Vector3(CaseWidth - 2f * frame, CaseHeight - 2f * frame, 0.006f), glass, false, false);

            // glass shelf in the middle; a warm light strip under the top and one under the shelf front
            float shelfY = CaseY + 0.005f;
            Box(group, "Shelf", new Vector3(x, shelfY, cz - 0.005f), new Vector3(CaseWidth - 2f * frame, 0.008f, CaseDepth - 0.03f), glass, false, false);
            Box(group, "LightStrip_Top", new Vector3(x, top - frame - 0.003f, front - 0.035f), new Vector3(CaseWidth - 2f * frame - 0.02f, 0.004f, 0.01f), strip, false);
            Box(group, "Valance", new Vector3(x, top - frame - 0.012f, front - 0.018f), new Vector3(CaseWidth - 2f * frame, 0.024f, 0.012f), walnut, false);
            Box(group, "LightStrip_Shelf", new Vector3(x, shelfY + 0.006f, back + 0.03f), new Vector3(CaseWidth - 2f * frame - 0.02f, 0.004f, 0.008f), strip, false);

            // three stands per level: round gem on a plinth, ring on a cone, emerald-cut gem on a plinth
            float itemZ = cz - 0.01f;
            float[] levels = { bottom + frame, shelfY + 0.004f };
            int index = gemOffset;
            for (int level = 0; level < levels.Length; level++)
            {
                float y = levels[level];
                for (int slot = -1; slot <= 1; slot++)
                {
                    Material gem = gems[index++ % gems.Length];
                    float ix = x + slot * 0.17f;
                    if (slot == 0)
                    {
                        // ring on a velvet cone with a small stone on top of the band
                        // ring standing upright in a slotted velvet block, stone on top of the band
                        Box(group, "RingBlock", new Vector3(ix, y + 0.012f, itemZ), new Vector3(0.05f, 0.024f, 0.035f), velvet, false);
                        const float ringScale = 0.016f; // torus: 2.1 units across: 3.4 cm ring
                        float ringCenter = y + 0.024f + 1.05f * ringScale - 0.004f;
                        GameObject band = MeshObject(group, "Ring", ring, new Vector3(ix, ringCenter, itemZ), new Vector3(ringScale, 0.07f, ringScale), brass, true);
                        band.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
                        MeshObject(group, "RingStone", gemRound, new Vector3(ix, ringCenter + 1.05f * ringScale + 0.004f, itemZ), Vector3.one * 0.3f, gem, true);
                    }
                    else
                    {
                        MeshObject(group, "Plinth", lowCylinder, new Vector3(ix, y + 0.02f, itemZ), new Vector3(0.06f, 0.04f, 0.06f), velvet, true);
                        Box(group, "PlinthTop", new Vector3(ix, y + 0.0405f, itemZ), new Vector3(0.05f, 0.001f, 0.05f), brass, false);
                        Mesh shape = slot < 0 ? gemRound : gemEmerald;
                        GameObject stone = MeshObject(group, "Gem", shape, new Vector3(ix, y + 0.041f + 0.016f, itemZ), Vector3.one * 0.85f, gem, true);
                        stone.transform.rotation = Quaternion.Euler(-25f, slot * 20f, 0f); // tilted towards the viewer
                    }
                }
            }

            AddCollider(group, new Vector3(x, CaseY, cz), new Vector3(CaseWidth, CaseHeight, CaseDepth));
        }

        // ------------------------------------------------------------------------------------------------------------
        // Plants, lights, art
        // ------------------------------------------------------------------------------------------------------------

        private static void BuildPlant(Transform parent, string name, Vector3 floorPoint, Mesh pot, Mesh blades, Material potMaterial, Material brass, Material leaf, Material soil)
        {
            // Tall, smooth planter with a brass rim and slender leaf blades (one mesh each).
            Transform group = Group(parent, name);
            MeshObject(group, "Planter", pot, floorPoint, Vector3.one, potMaterial, true);
            MeshObject(group, "Rim", lowCylinder, floorPoint + new Vector3(0f, 0.545f, 0f), new Vector3(0.31f, 0.012f, 0.31f), brass, true);
            MeshObject(group, "Soil", lowCylinder, floorPoint + new Vector3(0f, 0.53f, 0f), new Vector3(0.27f, 0.01f, 0.27f), soil, true);
            MeshObject(group, "Blades", blades, floorPoint + new Vector3(0f, 0.53f, 0f), Vector3.one, leaf, true);
            AddCollider(group, floorPoint + new Vector3(0f, 0.6f, 0f), new Vector3(0.32f, 1.2f, 0.32f));
        }

        private static void BuildSconce(Transform parent, string name, Vector3 wallPoint, Material brass, Material lamp)
        {
            Transform group = Group(parent, name);
            Box(group, "Plate", wallPoint + new Vector3(0f, 0f, 0.008f), new Vector3(0.08f, 0.2f, 0.016f), brass, false);
            Box(group, "Arm", wallPoint + new Vector3(0f, -0.05f, 0.055f), new Vector3(0.016f, 0.016f, 0.08f), brass, false);
            MeshObject(group, "Cup", lowCylinder, wallPoint + new Vector3(0f, -0.04f, 0.1f), new Vector3(0.05f, 0.025f, 0.05f), brass, true);
            MeshObject(group, "Shade", lowCylinder, wallPoint + new Vector3(0f, 0.035f, 0.1f), new Vector3(0.09f, 0.13f, 0.09f), lamp, true);
        }

        private static void BuildChandelier(Transform parent, Vector3 ceilingPoint, Material brass, Material lamp, Material crystal)
        {
            Transform group = Group(parent, "Chandelier");
            MeshObject(group, "Canopy", lowCylinder, ceilingPoint + new Vector3(0f, -0.02f, 0f), new Vector3(0.14f, 0.04f, 0.14f), brass, true);
            MeshObject(group, "Rod", lowCylinder, ceilingPoint + new Vector3(0f, -0.25f, 0f), new Vector3(0.015f, 0.46f, 0.015f), brass, true);
            MeshObject(group, "Ring", lowCylinder, ceilingPoint + new Vector3(0f, -0.5f, 0f), new Vector3(0.6f, 0.02f, 0.6f), brass, true);
            MeshObject(group, "Crystal", lowSphere, ceilingPoint + new Vector3(0f, -0.6f, 0f), new Vector3(0.1f, 0.16f, 0.1f), crystal, true);
            for (int i = 0; i < 6; i++)
            {
                float angle = i * Mathf.PI / 3f;
                Vector3 p = ceilingPoint + new Vector3(Mathf.Cos(angle) * 0.28f, -0.45f, Mathf.Sin(angle) * 0.28f);
                MeshObject(group, "Candle_" + i, lowCylinder, p, new Vector3(0.03f, 0.08f, 0.03f), lamp, true);
                MeshObject(group, "Bulb_" + i, lowSphere, p + new Vector3(0f, 0.06f, 0f), new Vector3(0.05f, 0.07f, 0.05f), lamp, true);
            }
        }

        private static void BuildArt(Transform parent, string name, Vector3 wallPoint, Material walnut, Material brass, Material art)
        {
            // One abstract piece on the right wall: a soft gold gradient canvas with a thin brass line, walnut frame.
            Transform group = Group(parent, name);
            const float w = 0.6f, h = 0.8f, x = RoomHalfWidth;
            float z = wallPoint.z, y = wallPoint.y;
            Box(group, "Frame", new Vector3(x - 0.015f, y, z), new Vector3(0.03f, h, w), walnut, false);
            Box(group, "Canvas", new Vector3(x - 0.032f, y, z), new Vector3(0.004f, h - 0.06f, w - 0.06f), art, false);
            Box(group, "Line", new Vector3(x - 0.035f, y - 0.08f, z), new Vector3(0.002f, 0.006f, w - 0.16f), brass, false);
        }

        // ------------------------------------------------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------------------------------------------------

        private static Transform Reset(Transform parent, string name)
        {
            Transform old = parent.Find(name);
            if (old != null)
            {
                Object.DestroyImmediate(old.gameObject);
            }

            return Group(parent, name);
        }

        private static Transform Group(Transform parent, string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            GameObjectUtility.SetStaticEditorFlags(go, StaticFlags);
            return go.transform;
        }

        private static Transform Box(Transform parent, string name, Vector3 worldCenter, Vector3 size, Material material, bool collider, bool opaque = true)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.position = worldCenter;
            go.transform.localScale = size;
            if (!collider)
            {
                Object.DestroyImmediate(go.GetComponent<Collider>());
            }

            Finish(go, material, opaque);
            return go.transform;
        }

        private static GameObject MeshObject(Transform parent, string name, Mesh mesh, Vector3 worldCenter, Vector3 size, Material material, bool opaque)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.position = worldCenter;
            go.transform.localScale = size;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            go.AddComponent<MeshRenderer>();
            Finish(go, material, opaque);
            return go;
        }

        private static void Finish(GameObject go, Material material, bool opaque)
        {
            var renderer = go.GetComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off; // baked / emissive look only
            renderer.receiveShadows = false;
            // Small props are lit from the baked light probes; only large flat pieces take lightmap space.
            Vector3 s = go.transform.lossyScale;
            bool large = opaque && Mathf.Max(s.x, s.z) * s.y > 0.5f;
            renderer.receiveGI = large ? ReceiveGI.Lightmaps : ReceiveGI.LightProbes;
            GameObjectUtility.SetStaticEditorFlags(go, opaque ? StaticFlags : StaticFlags & ~StaticEditorFlags.ContributeGI & ~StaticEditorFlags.OccluderStatic);
        }

        // Decor / invisible blockers live on Ignore Raycast so XRI rays (Default | UI) never stop on them.
        private const int BlockerLayer = 2;

        private static void AddCollider(Transform group, Vector3 worldCenter, Vector3 size)
        {
            var go = new GameObject("Collider");
            go.transform.SetParent(group, false);
            go.transform.position = worldCenter;
            go.AddComponent<BoxCollider>().size = size;
            go.layer = BlockerLayer;
            GameObjectUtility.SetStaticEditorFlags(go, StaticFlags);
        }

        private static TMP_Text Text(Transform parent, string name, Vector3 worldPosition, Quaternion rotation, string text, Vector2 size, float fontSize, FontStyles style, Color color)
        {
            var textObject = new GameObject(name, typeof(RectTransform));
            textObject.transform.SetParent(parent, false);
            textObject.transform.SetPositionAndRotation(worldPosition, rotation);
            var label = textObject.AddComponent<TextMeshPro>(); // 3D text: no canvas, no raycaster
            label.rectTransform.sizeDelta = size;          // metres: font size 1 = 0.1 m line
            label.text = text;
            label.fontSize = fontSize;
            label.fontStyle = style;
            label.color = color;
            label.alignment = TextAlignmentOptions.Center;
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.characterSpacing = 4f;
            var renderer = textObject.GetComponent<MeshRenderer>();
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            GameObjectUtility.SetStaticEditorFlags(textObject, StaticFlags & ~StaticEditorFlags.ContributeGI & ~StaticEditorFlags.OccluderStatic & ~StaticEditorFlags.BatchingStatic);
            return label;
        }

        private static Material Load(string name)
        {
            return AssetDatabase.LoadAssetAtPath<Material>($"{MaterialFolder}/{name}.mat");
        }

        private static Material[] LoadGems(params string[] names)
        {
            var list = new List<Material>();
            foreach (string n in names)
            {
                var m = AssetDatabase.LoadAssetAtPath<Material>($"Assets/_Project/Materials/Gems/{n}.mat");
                if (m != null)
                {
                    list.Add(m);
                }
            }

            return list.ToArray();
        }

        private static void RemoveUnusedMirrorMaterial()
        {
            string path = $"{MaterialFolder}/Boutique_Mirror.mat";
            if (AssetDatabase.LoadAssetAtPath<Material>(path) != null)
            {
                AssetDatabase.DeleteAsset(path); // the mirror is gone; it reflected the skybox
            }
        }

        private static Material GetOrCreateGlass()
        {
            string path = $"{MaterialFolder}/Boutique_Glass.mat";
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null)
            {
                material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                AssetDatabase.CreateAsset(material, path);
            }

            // Alpha-blended, no depth write. Panes are thin and few, so overdraw stays small.
            material.SetFloat("_Surface", 1f);
            material.SetFloat("_Blend", 0f);
            material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            material.SetFloat("_SrcBlendAlpha", (float)BlendMode.One);
            material.SetFloat("_DstBlendAlpha", (float)BlendMode.OneMinusSrcAlpha);
            material.SetFloat("_ZWrite", 0f);
            material.SetFloat("_Cull", (float)CullMode.Back);
            material.SetFloat("_Metallic", 0f);
            material.SetFloat("_Smoothness", 0.95f);
            material.SetColor("_BaseColor", new Color(0.82f, 0.9f, 0.95f, 0.16f));
            material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            material.SetOverrideTag("RenderType", "Transparent");
            material.renderQueue = (int)RenderQueue.Transparent;
            material.SetShaderPassEnabled("ShadowCaster", false);
            material.enableInstancing = true;
            EditorUtility.SetDirty(material);
            return material;
        }

        private static Material GetOrCreateFrostedGlass()
        {
            // Opaque frosted glass with a faint warm glow, as if lit from the far side. No transparency: no void behind.
            string path = $"{MaterialFolder}/Boutique_FrostedGlass.mat";
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null)
            {
                material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                AssetDatabase.CreateAsset(material, path);
            }

            material.SetColor("_BaseColor", new Color(0.88f, 0.86f, 0.82f, 1f));
            material.SetFloat("_Metallic", 0f);
            material.SetFloat("_Smoothness", 0.85f);
            material.SetColor("_EmissionColor", new Color(0.32f, 0.29f, 0.24f));
            material.EnableKeyword("_EMISSION");
            material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive;
            material.enableInstancing = true;
            EditorUtility.SetDirty(material);
            return material;
        }

        private static Material GetOrCreateArtMaterial()
        {
            // Soft vertical gold gradient (deep bronze at the bottom to pale gold at the top), 4 x 128 texture.
            string texturePath = $"{MaterialFolder}/Boutique_ArtGradient.png";
            if (!System.IO.File.Exists(texturePath))
            {
                var tex = new Texture2D(4, 128, TextureFormat.RGBA32, false);
                Color low = new Color(0.22f, 0.13f, 0.06f), mid = new Color(0.72f, 0.52f, 0.22f), high = new Color(0.98f, 0.9f, 0.68f);
                for (int y = 0; y < 128; y++)
                {
                    float t = y / 127f;
                    Color c = t < 0.55f ? Color.Lerp(low, mid, Mathf.SmoothStep(0f, 1f, t / 0.55f)) : Color.Lerp(mid, high, Mathf.SmoothStep(0f, 1f, (t - 0.55f) / 0.45f));
                    for (int x = 0; x < 4; x++)
                    {
                        tex.SetPixel(x, y, c);
                    }
                }

                System.IO.File.WriteAllBytes(texturePath, tex.EncodeToPNG());
                Object.DestroyImmediate(tex);
                AssetDatabase.ImportAsset(texturePath);
                var importer = (TextureImporter)AssetImporter.GetAtPath(texturePath);
                importer.wrapMode = TextureWrapMode.Clamp;
                importer.mipmapEnabled = false;
                importer.SaveAndReimport();
            }

            string path = $"{MaterialFolder}/Boutique_ArtGold.mat";
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material == null)
            {
                material = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                AssetDatabase.CreateAsset(material, path);
            }

            material.SetTexture("_BaseMap", AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath));
            material.SetColor("_BaseColor", Color.white);
            material.SetFloat("_Metallic", 0.2f);
            material.SetFloat("_Smoothness", 0.5f);
            material.SetTexture("_EmissionMap", AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath));
            material.SetColor("_EmissionColor", new Color(0.45f, 0.45f, 0.45f)); // soft glow so the gradient reads in the dim corner
            material.EnableKeyword("_EMISSION");
            material.globalIlluminationFlags = MaterialGlobalIlluminationFlags.BakedEmissive;
            material.enableInstancing = true;
            EditorUtility.SetDirty(material);
            return material;
        }

        private static Mesh GetOrCreateMesh(string name, System.Func<Mesh> build, bool rebuild = false)
        {
            string path = $"{MeshFolder}/{name}.asset";
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (mesh != null && !rebuild)
            {
                return mesh;
            }

            Mesh fresh = build();
            if (mesh != null)
            {
                mesh.Clear();
                mesh.SetVertices(fresh.vertices);
                mesh.SetNormals(fresh.normals);
                mesh.SetTriangles(fresh.triangles, 0);
                mesh.RecalculateBounds();
                Object.DestroyImmediate(fresh);
                EditorUtility.SetDirty(mesh);
                return mesh;
            }

            fresh.name = name;
            AssetDatabase.CreateAsset(fresh, path);
            return fresh;
        }

        /// <summary>Tall tapered planter (lathe, 16 sides, smooth normals), 0.55 m high, origin at the floor.</summary>
        private static Mesh BuildPlanter()
        {
            Vector2[] profile = // (radius, height), bottom to the top lip, then down inside to the soil level
            {
                new Vector2(0.0f, 0.0f), new Vector2(0.10f, 0.0f), new Vector2(0.11f, 0.03f), new Vector2(0.125f, 0.2f),
                new Vector2(0.145f, 0.45f), new Vector2(0.15f, 0.54f), new Vector2(0.13f, 0.54f), new Vector2(0.125f, 0.5f),
            };
            return Lathe(profile, 16);
        }

        private static Mesh Lathe(Vector2[] profile, int sides)
        {
            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            for (int i = 0; i <= sides; i++)
            {
                float a = i * Mathf.PI * 2f / sides;
                foreach (Vector2 p in profile)
                {
                    vertices.Add(new Vector3(Mathf.Cos(a) * p.x, p.y, Mathf.Sin(a) * p.x));
                }
            }

            int n = profile.Length;
            for (int i = 0; i < sides; i++)
            {
                for (int j = 0; j < n - 1; j++)
                {
                    int a = i * n + j, b = (i + 1) * n + j;
                    triangles.AddRange(new[] { a, a + 1, b + 1, a, b + 1, b });
                }
            }

            var mesh = new Mesh();
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>
        /// Slender upright leaf blades (snake-plant style), double sided, about 0.75 m tall. Fixed seed so both plants match.
        /// </summary>
        private static Mesh BuildPlantBlades()
        {
            var random = new System.Random(494);
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var triangles = new List<int>();
            const int count = 13;
            for (int i = 0; i < count; i++)
            {
                float ring = i == 0 ? 0f : (i < 6 ? 0.04f : 0.085f);
                float angle = i * 2.4f; // golden-angle spread
                Vector3 basePoint = new Vector3(Mathf.Cos(angle) * ring, 0f, Mathf.Sin(angle) * ring);
                float height = 0.5f + (float)random.NextDouble() * 0.3f - ring * 1.5f;
                float width = 0.045f + (float)random.NextDouble() * 0.015f;
                Vector3 lean = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * (ring * 1.2f + 0.02f);
                Vector3 facing = Quaternion.Euler(0f, angle * Mathf.Rad2Deg + 90f + (float)random.NextDouble() * 40f, 0f) * Vector3.right;

                Vector3 b0 = basePoint - facing * width * 0.5f, b1 = basePoint + facing * width * 0.5f;
                Vector3 midCenter = basePoint + Vector3.up * height * 0.55f + lean * 0.5f;
                Vector3 m0 = midCenter - facing * width * 0.55f, m1 = midCenter + facing * width * 0.55f;
                Vector3 tip = basePoint + Vector3.up * height + lean;
                Vector3 normal = Vector3.Cross(facing, Vector3.up).normalized;

                for (int s = 0; s < 2; s++)
                {
                    int start = vertices.Count;
                    vertices.AddRange(new[] { b0, b1, m0, m1, tip });
                    Vector3 nrm = s == 0 ? -normal : normal; // front winding faces -normal
                    for (int k = 0; k < 5; k++)
                    {
                        normals.Add(nrm);
                    }

                    int[] tri = { 0, 2, 3, 0, 3, 1, 2, 4, 3 };
                    if (s == 1)
                    {
                        tri = new[] { 0, 3, 2, 0, 1, 3, 2, 3, 4 };
                    }

                    foreach (int t in tri)
                    {
                        triangles.Add(start + t);
                    }
                }
            }

            var mesh = new Mesh();
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>20-triangle sphere (flat shaded), radius 0.5.</summary>
        private static Mesh BuildIcosahedron()
        {
            float t = (1f + Mathf.Sqrt(5f)) / 2f;
            Vector3[] p =
            {
                new Vector3(-1, t, 0), new Vector3(1, t, 0), new Vector3(-1, -t, 0), new Vector3(1, -t, 0),
                new Vector3(0, -1, t), new Vector3(0, 1, t), new Vector3(0, -1, -t), new Vector3(0, 1, -t),
                new Vector3(t, 0, -1), new Vector3(t, 0, 1), new Vector3(-t, 0, -1), new Vector3(-t, 0, 1),
            };
            int[] f =
            {
                0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11, 1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
                3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9, 4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1,
            };
            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            for (int i = 0; i < f.Length; i++)
            {
                vertices.Add(p[f[i]].normalized * 0.5f);
                triangles.Add(i);
            }

            var mesh = new Mesh();
            mesh.SetVertices(vertices);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>Closed cylinder, 1 unit tall and 1 unit across, centred on the origin.</summary>
        private static Mesh BuildCylinder(int sides)
        {
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var triangles = new List<int>();
            for (int i = 0; i <= sides; i++)
            {
                float a = i * Mathf.PI * 2f / sides;
                var n = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
                vertices.Add(n * 0.5f + Vector3.down * 0.5f); normals.Add(n);
                vertices.Add(n * 0.5f + Vector3.up * 0.5f); normals.Add(n);
            }

            for (int i = 0; i < sides; i++)
            {
                int b = i * 2;
                triangles.AddRange(new[] { b, b + 1, b + 3, b, b + 3, b + 2 });
            }

            for (int cap = 0; cap < 2; cap++)
            {
                float y = cap == 0 ? -0.5f : 0.5f;
                Vector3 n = cap == 0 ? Vector3.down : Vector3.up;
                int center = vertices.Count;
                vertices.Add(new Vector3(0f, y, 0f)); normals.Add(n);
                for (int i = 0; i < sides; i++)
                {
                    float a = i * Mathf.PI * 2f / sides;
                    vertices.Add(new Vector3(Mathf.Cos(a) * 0.5f, y, Mathf.Sin(a) * 0.5f)); normals.Add(n);
                }

                for (int i = 0; i < sides; i++)
                {
                    int a0 = center + 1 + i, a1 = center + 1 + (i + 1) % sides;
                    triangles.AddRange(cap == 0 ? new[] { center, a0, a1 } : new[] { center, a1, a0 });
                }
            }

            var mesh = new Mesh();
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetTriangles(triangles, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static int CountTriangles(Transform root)
        {
            int total = 0;
            foreach (MeshFilter filter in root.GetComponentsInChildren<MeshFilter>(true))
            {
                if (filter.sharedMesh != null && filter.GetComponent<TMP_Text>() == null)
                {
                    total += filter.sharedMesh.triangles.Length / 3;
                }
            }

            return total;
        }
    }
}
