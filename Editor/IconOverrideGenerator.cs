using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;

namespace Synthos.IconOverrides
{
    public class IconOverrideGenerator : EditorWindow
    {
        [Serializable]
        public class MenuItemEntry
        {
            public string fullPath = "";
            public string itemName = "";
            public string parentPath = "";
            // Path this entry's children use as their parentPath: fullPath, or the "Name.dup.N" form for 2nd+ same-named folders
            public string treePath = "";
            public int depth = 0;
            public VRCExpressionsMenu.Control.ControlType controlType;
            public Texture2D originalIcon;
            public Texture2D overrideIcon;
            public bool isSubMenu;
            public bool isFolderExpanded = true;
        }

        private enum FilterMode
        {
            All,
            OverriddenOnly,
            MissingOnly,
            SubmenusOnly
        }

        // Serialized so the list and assigned overrides survive script recompiles / domain reloads

        // Target avatar & prefab paths
        [SerializeField] private VRCAvatarDescriptor targetAvatar;
        [SerializeField] private GameObject existingOverridePrefab;
        [SerializeField] private string outputFolderPath = "Assets/_IconOverrides";
        [SerializeField] private string prefabFileName = "";
        [SerializeField] private string iconFolderSearchPath = "Assets";

        // Filter & Search
        [SerializeField] private string searchFilter = "";
        [SerializeField] private FilterMode currentFilter = FilterMode.All;
        [SerializeField] private Vector2 scrollPos;

        // Data cache
        [SerializeField] private List<MenuItemEntry> flatItems = new List<MenuItemEntry>();
        // Paths the user removed from the list; their SetIcon components are dropped on generate
        [SerializeField] private List<string> removedPaths = new List<string>();
        // Paths whose override the user cleared. A row with no override that isn't in here just hasn't been
        // loaded yet, so it is filled from the target prefab; a cleared one never is, and its SetIcon is dropped on generate
        [SerializeField] private List<string> clearedPaths = new List<string>();
        // True once a scan has run for the current avatar, so the list sections stay up even when every row is removed
        [SerializeField] private bool hasScanned = false;
        [SerializeField] private string scanStatusMessage = "Select an avatar and click 'Scan Avatar Menus' to start.";
        [SerializeField] private MessageType scanStatusType = MessageType.Info;

        // Settings
        [SerializeField] private bool optimizeTexturesOnGenerate = true;
        [SerializeField] private bool excludeEditorOnly = true;

        // Cached Reflection Types for VRCFury
        private static Type _vrcfuryType;
        private static Type _setIconType;
        private static bool _typesInitialized = false;

        [MenuItem("Window/Synthos/Icon Override Generator", priority = 50)]
        [MenuItem("Tools/Synthos/Icon Override Generator", priority = 50)]
        public static void ShowWindow()
        {
            var window = GetWindow<IconOverrideGenerator>("Icon Override Gen");
            window.minSize = new Vector2(480, 600);
            window.Show();
        }

        private void OnEnable()
        {
            InitVRCFuryReflection();
            AutoDetectAvatar();
        }

        private static void InitVRCFuryReflection()
        {
            if (_typesInitialized) return;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (_vrcfuryType == null) _vrcfuryType = assembly.GetType("VF.Model.VRCFury");
                if (_setIconType == null) _setIconType = assembly.GetType("VF.Model.Feature.SetIcon");
            }

            _typesInitialized = true;
        }

        private void AutoDetectAvatar()
        {
            if (targetAvatar != null) return;

            // A list from an earlier scan belongs to the avatar it was scanned from. If that avatar is gone
            // (e.g. another scene was opened), picking a new one here would let Generate write the old list
            // under the new avatar's prefab name, so keep the list and ask the user instead.
            if (flatItems.Count > 0 || hasScanned)
            {
                scanStatusMessage = "The scanned avatar is no longer in the open scene. Pick an avatar to start a new list, or reopen its scene.";
                scanStatusType = MessageType.Warning;
                return;
            }

            var descriptors = FindObjectsOfType<VRCAvatarDescriptor>();
            if (descriptors != null && descriptors.Length > 0)
            {
                targetAvatar = descriptors[0];
                UpdateDefaultPrefabName();
            }
        }

        private void UpdateDefaultPrefabName()
        {
            if (targetAvatar != null)
            {
                prefabFileName = $"{targetAvatar.gameObject.name}_IconOverrides.prefab";
            }
            else if (string.IsNullOrEmpty(prefabFileName))
            {
                prefabFileName = "Avatar_IconOverrides.prefab";
            }
        }

        private void OnGUI()
        {
            InitVRCFuryReflection();

            EditorGUILayout.Space(6);
            DrawHeader();
            EditorGUILayout.Space(6);

            DrawAvatarSelection();
            EditorGUILayout.Space(6);

            if (flatItems.Count > 0 || hasScanned)
            {
                if (flatItems.Count == 0) EditorGUILayout.HelpBox(scanStatusMessage, scanStatusType);
                else if (targetAvatar == null)
                    EditorGUILayout.HelpBox("The avatar this list was scanned from is not in the open scene. The list and prefab name still belong to it; pick an avatar to start a new list.", MessageType.Warning);

                DrawAutoMatchSection();
                EditorGUILayout.Space(6);

                DrawSearchAndFilterBar();
                EditorGUILayout.Space(4);

                DrawMenuTree();
                EditorGUILayout.Space(6);

                DrawGenerationSection();
            }
            else
            {
                EditorGUILayout.HelpBox(scanStatusMessage, scanStatusType);
            }

            EditorGUILayout.Space(6);
        }

        private void DrawHeader()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("🎨 VRCFury Menu Icon Override Generator", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("Reads the compiled VRCFury expressions menu, allows easy icon assignment, and generates an icon override prefab.", EditorStyles.miniLabel);
            }
        }

        private void DrawAvatarSelection()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("Target Avatar", EditorStyles.boldLabel);

                var newAvatar = (VRCAvatarDescriptor)EditorGUILayout.ObjectField("Avatar Descriptor", targetAvatar, typeof(VRCAvatarDescriptor), true);
                if (newAvatar != targetAvatar)
                {
                    // The scanned list belongs to the previous avatar, so drop it rather than generating it under the new name
                    bool hasEdits = flatItems.Any(i => i.overrideIcon != null) || removedPaths.Count > 0 || clearedPaths.Count > 0;
                    if (!hasEdits || EditorUtility.DisplayDialog("Switch Avatar?", "Switching avatar clears the current menu list, and any overrides, clears and removals not yet generated into a prefab.", "Switch", "Cancel"))
                    {
                        targetAvatar = newAvatar;
                        flatItems.Clear();
                        removedPaths.Clear();
                        clearedPaths.Clear();
                        // Load Existing belongs to the old avatar's list too; keeping it would merge into the new one on scan
                        existingOverridePrefab = null;
                        hasScanned = false;
                        scanStatusMessage = "Avatar changed. Click 'Scan / Read Avatar Menus' to load its menu.";
                        scanStatusType = MessageType.Info;
                        UpdateDefaultPrefabName();
                        // The list was cleared mid-pass; redraw rather than draw the rest against the old layout
                        GUIUtility.ExitGUI();
                    }
                }

                EditorGUILayout.Space(4);

                // No inactive-object option: VRCFury builds from its components on inactive objects too
                excludeEditorOnly = EditorGUILayout.ToggleLeft("Exclude EditorOnly Objects", excludeEditorOnly);

                EditorGUILayout.Space(2);

                EditorGUILayout.BeginHorizontal();
                GUI.backgroundColor = new Color(0.35f, 0.85f, 0.45f);
                if (GUILayout.Button("🔍 Scan / Read Avatar Menus", GUILayout.Height(28)))
                {
                    GUI.backgroundColor = Color.white;
                    ScanAvatarMenus();
                    // The scan changes which controls this pass draws (the Clear button, the whole list), which
                    // no longer matches the layout Unity cached for this event, so end the pass and redraw
                    GUIUtility.ExitGUI();
                }
                GUI.backgroundColor = Color.white;

                if (flatItems.Count > 0)
                {
                    if (GUILayout.Button("Clear All Overrides", GUILayout.Height(28), GUILayout.Width(130)))
                    {
                        if (EditorUtility.DisplayDialog("Clear All Overrides?", "Are you sure you want to reset all assigned override icons in the list?", "Yes, Clear", "Cancel"))
                        {
                            ClearAllOverrides();
                        }
                    }
                }
                EditorGUILayout.EndHorizontal();

                // Optional existing prefab loader
                EditorGUILayout.Space(4);
                EditorGUILayout.BeginHorizontal();
                existingOverridePrefab = (GameObject)EditorGUILayout.ObjectField(new GUIContent("Load Existing Overrides", "Drop an existing Icon Overrides prefab or GameObject to populate current overrides."), existingOverridePrefab, typeof(GameObject), false);
                if (existingOverridePrefab != null && GUILayout.Button("Apply", GUILayout.Width(60)))
                {
                    LoadFromExistingObject(existingOverridePrefab);
                }
                EditorGUILayout.EndHorizontal();
            }
        }

        private void DrawAutoMatchSection()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("⚡ Smart Icon Auto-Matcher", EditorStyles.boldLabel);
                EditorGUILayout.LabelField("Select a folder of icons to automatically match filenames to menu item names.", EditorStyles.miniLabel);

                EditorGUILayout.BeginHorizontal();
                iconFolderSearchPath = EditorGUILayout.TextField("Icons Folder", iconFolderSearchPath);
                if (GUILayout.Button("Browse", GUILayout.Width(60)))
                {
                    string selected = BrowseForProjectFolder("Select Menu Icons Folder");
                    if (selected != null) iconFolderSearchPath = selected;
                }
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.Space(2);
                GUI.backgroundColor = new Color(0.4f, 0.75f, 1f);
                if (GUILayout.Button("✨ Auto-Match Icons from Folder", GUILayout.Height(24)))
                {
                    AutoMatchIconsFromFolder(iconFolderSearchPath);
                }
                GUI.backgroundColor = Color.white;
            }
        }

        private void DrawSearchAndFilterBar()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("Search:", GUILayout.Width(50));
                searchFilter = EditorGUILayout.TextField(searchFilter, EditorStyles.toolbarSearchField);
                if (GUILayout.Button("✕", EditorStyles.toolbarButton, GUILayout.Width(22)))
                {
                    searchFilter = "";
                    GUI.FocusControl(null);
                }
                EditorGUILayout.EndHorizontal();

                EditorGUILayout.Space(2);

                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField("Filter:", GUILayout.Width(50));

                int overrideCount = flatItems.Count(i => i.overrideIcon != null);
                int missingCount = flatItems.Count(i => i.originalIcon == null && i.overrideIcon == null);

                if (GUILayout.Toggle(currentFilter == FilterMode.All, $"All ({flatItems.Count})", EditorStyles.miniButtonLeft))
                    currentFilter = FilterMode.All;
                if (GUILayout.Toggle(currentFilter == FilterMode.OverriddenOnly, $"Overridden ({overrideCount})", EditorStyles.miniButtonMid))
                    currentFilter = FilterMode.OverriddenOnly;
                if (GUILayout.Toggle(currentFilter == FilterMode.MissingOnly, $"Missing Icons ({missingCount})", EditorStyles.miniButtonMid))
                    currentFilter = FilterMode.MissingOnly;
                if (GUILayout.Toggle(currentFilter == FilterMode.SubmenusOnly, "Folders Only", EditorStyles.miniButtonRight))
                    currentFilter = FilterMode.SubmenusOnly;

                GUILayout.FlexibleSpace();

                if (GUILayout.Button("Expand All", EditorStyles.miniButtonLeft))
                    SetAllFoldersExpanded(true);
                if (GUILayout.Button("Collapse All", EditorStyles.miniButtonRight))
                    SetAllFoldersExpanded(false);

                EditorGUILayout.EndHorizontal();
            }
        }

        private void DrawMenuTree()
        {
            var visibleItems = GetFilteredItems();

            EditorGUILayout.LabelField($"Expressions Menu Hierarchy ({visibleItems.Count} items shown):", EditorStyles.boldLabel);

            scrollPos = EditorGUILayout.BeginScrollView(scrollPos, GUILayout.MinHeight(260), GUILayout.ExpandHeight(true));
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                if (flatItems.Count == 0)
                {
                    EditorGUILayout.LabelField("No items in the list.", EditorStyles.miniLabel);
                }
                else if (visibleItems.Count == 0)
                {
                    EditorGUILayout.LabelField("No menu items match the current filter/search.", EditorStyles.miniLabel);
                }
                else
                {
                    // Rows sharing a path are noted so the user knows they move together
                    pathCounts.Clear();
                    foreach (var i in flatItems)
                    {
                        pathCounts[i.fullPath ?? ""] = pathCounts.TryGetValue(i.fullPath ?? "", out var c) ? c + 1 : 1;
                    }

                    foreach (var item in visibleItems)
                    {
                        DrawMenuItemRow(item);
                    }
                }
            }
            EditorGUILayout.EndScrollView();
        }

        // Rows per fullPath (case-insensitive), rebuilt each time the tree is drawn
        private readonly Dictionary<string, int> pathCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private void DrawMenuItemRow(MenuItemEntry item)
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox, GUILayout.MinHeight(48));

            // Indentation
            GUILayout.Space(item.depth * 16);

            // Folder foldout or spacer
            if (item.isSubMenu)
            {
                item.isFolderExpanded = EditorGUILayout.Foldout(item.isFolderExpanded, GUIContent.none, true);
            }
            else
            {
                GUILayout.Space(14);
            }

            // Original Icon thumbnail / badge (40x40)
            if (item.originalIcon != null)
            {
                GUILayout.Box(new GUIContent(item.originalIcon, "Current Avatar Icon"), GUILayout.Width(40), GUILayout.Height(40));
            }
            else
            {
                GUILayout.Box(new GUIContent("None", "No Icon Currently Assigned"), GUILayout.Width(40), GUILayout.Height(40));
            }

            GUILayout.Space(6);

            // Item Name & Control Type
            string typeLabel = GetControlTypeShortLabel(item.controlType);
            string titleText = string.IsNullOrEmpty(item.itemName) ? "<Unnamed>" : item.itemName;
            
            EditorGUILayout.BeginVertical(GUILayout.MinWidth(150));
            EditorGUILayout.Space(3);
            EditorGUILayout.LabelField(titleText, EditorStyles.boldLabel);
            EditorGUILayout.LabelField($"[{typeLabel}]  {item.fullPath}", EditorStyles.miniLabel);
            if (pathCounts.TryGetValue(item.fullPath ?? "", out int sameCount) && sameCount > 1)
            {
                EditorGUILayout.LabelField(new GUIContent($"shares path with {sameCount - 1} other item(s)", "VRCFury applies one SetIcon to every control with this path, so these items always share one override icon."), EditorStyles.miniLabel);
            }
            EditorGUILayout.EndVertical();

            GUILayout.FlexibleSpace();

            // Override Icon Object Field with proper thumbnail preview (Height: 40px, Width: 180px)
            EditorGUI.BeginChangeCheck();
            var newOverride = (Texture2D)EditorGUILayout.ObjectField(item.overrideIcon, typeof(Texture2D), false, GUILayout.Width(180), GUILayout.Height(40));
            if (EditorGUI.EndChangeCheck())
            {
                SetOverrideForPath(item.fullPath, newOverride);
            }

            GUILayout.Space(6);

            // Action Buttons Group (Clear / Copy / Remove)
            EditorGUILayout.BeginVertical(GUILayout.Width(110));
            EditorGUILayout.BeginHorizontal();

            // Quick Clear button
            GUI.enabled = item.overrideIcon != null;
            if (GUILayout.Button(new GUIContent("Clear", "Clear assigned override icon"), EditorStyles.miniButtonLeft, GUILayout.Width(52), GUILayout.Height(19)))
            {
                SetOverrideForPath(item.fullPath, null);
            }
            GUI.enabled = true;

            // Copy Path button
            if (GUILayout.Button(new GUIContent("Copy", "Copy menu path to clipboard"), EditorStyles.miniButtonRight, GUILayout.Width(52), GUILayout.Height(19)))
            {
                EditorGUIUtility.systemCopyBuffer = item.fullPath;
                ShowNotification(new GUIContent($"Copied: {item.fullPath}"));
            }
            EditorGUILayout.EndHorizontal();

            // Exclude from list button
            if (GUILayout.Button(new GUIContent("Remove Item", "Exclude this item from the override list"), EditorStyles.miniButton, GUILayout.Width(106), GUILayout.Height(19)))
            {
                RemoveMenuItem(item);
            }
            EditorGUILayout.EndVertical();

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.Space(2);
        }

        private void DrawGenerationSection()
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("📦 Generate Icon Override Prefab", EditorStyles.boldLabel);

                // Output Folder
                EditorGUILayout.BeginHorizontal();
                outputFolderPath = EditorGUILayout.TextField("Output Folder", outputFolderPath);
                if (GUILayout.Button("Browse", GUILayout.Width(60)))
                {
                    string selected = BrowseForProjectFolder("Select Output Folder");
                    if (selected != null) outputFolderPath = selected;
                }
                EditorGUILayout.EndHorizontal();

                // Prefab Filename (".prefab" is added when the path is built, not while typing)
                prefabFileName = EditorGUILayout.TextField("Prefab Name", prefabFileName);

                int overrideCount = flatItems.Count(i => i.overrideIcon != null);

                // Texture Optimizer checkbox
                optimizeTexturesOnGenerate = EditorGUILayout.Toggle(new GUIContent("Optimize Textures on Generate", "Automatically applies crunch compression & mobile/PC texture settings to assigned icons (no mipmaps; 128px ETC2/ASTC on Android & iOS, 256px DXT on PC, crunched). Import settings are per texture, so this also affects anything else using the same texture. Only Default/Sprite/GUI textures under Assets are changed."), optimizeTexturesOnGenerate);

                EditorGUILayout.Space(4);

                GUI.backgroundColor = overrideCount > 0 ? new Color(0.3f, 0.9f, 0.4f) : Color.gray;
                if (GUILayout.Button($"🚀 Generate Icon Prefab ({overrideCount} Overrides)", GUILayout.Height(34)))
                {
                    GenerateIconPrefab();
                }
                GUI.backgroundColor = Color.white;
            }
        }

        #region Menu Extraction & Compilation Engine

        public void ScanAvatarMenus()
        {
            if (targetAvatar == null)
            {
                EditorUtility.DisplayDialog("Avatar Missing", "Please select a target Avatar Descriptor first.", "OK");
                return;
            }

            var removedSet = new HashSet<string>(removedPaths, StringComparer.OrdinalIgnoreCase);
            var clearedSet = new HashSet<string>(clearedPaths, StringComparer.OrdinalIgnoreCase);

            // 1. The overrides currently in the list always win. Removed paths are left out, so a path shared by a
            //    removed row and a kept one can't come back through the kept row.
            var overrides = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
            foreach (var i in flatItems)
            {
                if (i.overrideIcon != null && !removedSet.Contains(i.fullPath) && !overrides.ContainsKey(i.fullPath))
                    overrides[i.fullPath] = i.overrideIcon;
            }

            // 2. The target prefab on disk and the Load Existing prefab fill every other path, except ones the user
            //    removed or cleared, so a rescan never undoes a Remove or a Clear
            void Fill(Dictionary<string, Texture2D> source)
            {
                foreach (var kvp in source)
                {
                    if (removedSet.Contains(kvp.Key) || clearedSet.Contains(kvp.Key) || overrides.ContainsKey(kvp.Key)) continue;
                    overrides[kvp.Key] = kvp.Value;
                }
            }

            string targetPrefabPath = GetTargetPrefabPath();
            if (File.Exists(targetPrefabPath))
            {
                var prefabObj = AssetDatabase.LoadAssetAtPath<GameObject>(targetPrefabPath);
                if (prefabObj != null) Fill(ExtractOverridesFromObject(prefabObj));
            }
            if (existingOverridePrefab != null) Fill(ExtractOverridesFromObject(existingOverridePrefab));

            // 3. Build the new list on the side and only swap it in on success, so a failed scan leaves the
            //    current list (and every clear and removal in it) untouched
            var previousItems = flatItems;
            flatItems = new List<MenuItemEntry>();
            bool succeeded = false;
            int menuItemCount = 0;

            VRCExpressionsMenu compiledRoot = null;
            try
            {
                compiledRoot = BuildCompleteAvatarMenu(targetAvatar);

                if (compiledRoot != null && compiledRoot.controls != null && compiledRoot.controls.Count > 0)
                    TraverseMenu(compiledRoot, "", 0, new HashSet<VRCExpressionsMenu>());

                // Removed items (and everything under a removed folder) stay out until the avatar changes
                // or an override for them is loaded with Load Existing
                RemoveRowsAndDescendants(flatItems.Where(i => removedSet.Contains(i.fullPath)).ToList());
                menuItemCount = flatItems.Count;
                succeeded = true;
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                scanStatusMessage = $"Error scanning avatar menus: {ex.Message}. The previous list was kept.";
                scanStatusType = MessageType.Error;
            }
            finally
            {
                DestroyCompiledMenu();
            }

            if (!succeeded)
            {
                flatItems = previousItems;
                return;
            }
            hasScanned = true;

            // Every row with a given path gets its override, not just the first
            var matchedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in flatItems)
            {
                if (overrides.TryGetValue(item.fullPath, out var tex))
                {
                    item.overrideIcon = tex;
                    matchedPaths.Add(item.fullPath);
                }
            }

            // Overrides for paths not on this avatar (from the list, the prefab or Load Existing) are kept as their own rows
            int preservedCount = 0;
            foreach (var kvp in overrides)
            {
                if (matchedPaths.Contains(kvp.Key)) continue;
                flatItems.Add(CreatePreservedEntry(kvp.Key, kvp.Value));
                preservedCount++;
            }

            if (menuItemCount == 0)
            {
                scanStatusMessage = "No expressions menu controls found on this avatar.";
                scanStatusType = MessageType.Warning;
            }
            else
            {
                scanStatusMessage = $"Loaded {menuItemCount} menu items from the avatar"
                    + (preservedCount > 0 ? $", plus {preservedCount} saved override(s) for paths not on it." : ".");
                scanStatusType = MessageType.Info;
            }

            // Without VRCFury's types the scan only sees the descriptor's base menu, and saved overrides in
            // prefabs can't be read, so say so instead of reporting a normal-looking result
            if (_vrcfuryType == null || _setIconType == null)
            {
                scanStatusMessage += "\n\nVRCFury was not found: only the descriptor's base menu was read, overrides saved in prefabs could not be loaded, and Generate will not work. Install VRCFury and rescan.";
                scanStatusType = MessageType.Warning;
            }
        }

        private static MenuItemEntry CreatePreservedEntry(string fullPath, Texture2D overrideIcon)
        {
            var segments = SplitPath(fullPath);
            return new MenuItemEntry
            {
                fullPath = fullPath,
                treePath = fullPath,
                itemName = segments.Count > 0 ? segments[segments.Count - 1] : fullPath,
                parentPath = string.Join("/", segments.Take(segments.Count - 1).Select(EscapeSlash)),
                depth = segments.Count > 1 ? segments.Count - 1 : 0,
                controlType = VRCExpressionsMenu.Control.ControlType.Button,
                originalIcon = null,
                overrideIcon = overrideIcon,
                isSubMenu = false
            };
        }

        private static void DestroyCompiledMenu()
        {
            // Only menus the builder created are destroyed. Walking the tree instead is unsafe: a cloned non-folder
            // control can keep a stale subMenu reference to a real menu asset (common after retyping a folder).
            // This also covers menus detached from the tree (e.g. a folder that was moved away) or left over from a failed build.
            foreach (var menu in CreatedMenus)
            {
                if (menu != null) DestroyImmediate(menu);
            }
            CreatedMenus.Clear();
        }

        // Every menu the builder creates is recorded here so none can leak, whether or not it ends up in the final tree
        private static readonly List<VRCExpressionsMenu> CreatedMenus = new List<VRCExpressionsMenu>();

        private static VRCExpressionsMenu CreateMenu(string menuName)
        {
            var menu = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
            menu.controls = new List<VRCExpressionsMenu.Control>();
            menu.name = menuName;
            CreatedMenus.Add(menu);
            return menu;
        }

        private bool ShouldProcessObject(GameObject obj)
        {
            if (obj == null) return false;

            // Inactive objects are kept: VRCFury collects its components with GetComponentsInChildren(true)

            // EditorOnly / DeleteDuringUpload check
            if (excludeEditorOnly)
            {
                var current = obj.transform;
                while (current != null)
                {
                    if (current.gameObject.CompareTag("EditorOnly")) return false;

                    if (_vrcfuryType != null)
                    {
                        var vfComps = current.GetComponents(_vrcfuryType);
                        foreach (var vf in vfComps)
                        {
                            var content = _vrcfuryType.GetField("content")?.GetValue(vf);
                            if (content != null && content.GetType().Name == "DeleteDuringUpload")
                            {
                                return false;
                            }
                        }
                    }

                    current = current.parent;
                }
            }

            return true;
        }

        // Mirrors VRCFuryEditorUtils.IsInRagdollSystem: VRCFury skips its components inside ragdoll / clone copies
        // of the avatar (checked up through every ancestor, including above the avatar root)
        private static bool IsInRagdollSystem(Transform t)
        {
            for (; t != null; t = t.parent)
            {
                string n = t.name;
                if (n == "Ragdoll System" || n == "CarbonCopy Container" || n.StartsWith("CloneContainer", StringComparison.Ordinal)
                    || n == "DexClone_worldSpace" || n == "CCopy World Space") return true;
            }
            return false;
        }

        private VRCExpressionsMenu BuildCompleteAvatarMenu(VRCAvatarDescriptor avatar)
        {
            CreatedMenus.Clear();
            var rootMenu = CreateMenu("Root");
            try
            {
                return BuildAvatarMenuTree(avatar, rootMenu);
            }
            catch
            {
                // The caller never receives the root on failure, so the partial tree has to be cleaned up here
                DestroyCompiledMenu();
                throw;
            }
        }

        private VRCExpressionsMenu BuildAvatarMenuTree(VRCAvatarDescriptor avatar, VRCExpressionsMenu rootMenu)
        {
            // 1. Base Menu from Avatar Descriptor
            if (avatar.expressionsMenu != null)
            {
                MergeMenu(rootMenu, "", avatar.expressionsMenu);
            }

            // 2. Scan VRCFury components across all children
            InitVRCFuryReflection();
            var moves = new List<Tuple<string, string>>();
            var iconOverrides = new List<Tuple<string, Texture2D>>();

            if (_vrcfuryType != null)
            {
                var vrcfComponents = avatar.GetComponentsInChildren(_vrcfuryType, true);
                var contentField = _vrcfuryType.GetField("content");
                var configField = _vrcfuryType.GetField("config");

                foreach (var comp in vrcfComponents)
                {
                    if (comp == null) continue;
                    // No enabled check: VRCFury builds disabled components as well
                    if (IsInRagdollSystem(comp.transform)) continue;
                    if (!ShouldProcessObject(comp.gameObject)) continue;

                    var features = new List<object>();

                    var content = contentField?.GetValue(comp);
                    if (content != null) features.Add(content);

                    // Legacy config.features fallback
                    var config = configField?.GetValue(comp);
                    if (config != null)
                    {
                        var configFeaturesField = config.GetType().GetField("features");
                        if (configFeaturesField?.GetValue(config) is System.Collections.IEnumerable list)
                        {
                            foreach (var f in list) if (f != null) features.Add(f);
                        }
                    }

                    foreach (var feature in features)
                    {
                        ProcessVRCFuryFeature(feature, rootMenu, moves, iconOverrides);
                    }
                }
            }

            // 3. SetIcons and moves, ordered like VRCFury's MenuChangesService: every SetIcon is tried first, and
            //    the ones that haven't changed anything yet are retried after each successful move
            var pendingIcons = new List<Tuple<string, Texture2D>>(iconOverrides);
            void ApplyPendingIcons()
            {
                pendingIcons.RemoveAll(i => SetIconInMenu(rootMenu, i.Item1, i.Item2));
            }

            ApplyPendingIcons();
            foreach (var item in moves)
            {
                if (MoveItemInMenu(rootMenu, item.Item1, item.Item2)) ApplyPendingIcons();
            }

            return rootMenu;
        }

        private void ProcessVRCFuryFeature(object feature, VRCExpressionsMenu rootMenu, List<Tuple<string, string>> moves, List<Tuple<string, Texture2D>> iconOverrides)
        {
            if (feature == null) return;
            string typeName = feature.GetType().Name;

            // FullController
            if (typeName == "FullController")
            {
                var menusField = feature.GetType().GetField("menus");
                if (menusField?.GetValue(feature) is System.Collections.IEnumerable menuList)
                {
                    foreach (var entry in menuList)
                    {
                        var menuField = entry.GetType().GetField("menu");
                        var prefixField = entry.GetType().GetField("prefix");

                        var guidMenu = menuField?.GetValue(entry);
                        var prefix = prefixField?.GetValue(entry) as string ?? "";

                        var expressionsMenu = ResolveGuidMenu(guidMenu);
                        if (expressionsMenu != null)
                        {
                            MergeMenu(rootMenu, prefix, expressionsMenu);
                        }
                    }
                }
            }
            // Toggle
            else if (typeName == "Toggle")
            {
                var nameField = feature.GetType().GetField("name");
                var enableIconField = feature.GetType().GetField("enableIcon");
                var iconField = feature.GetType().GetField("icon");
                var sliderField = feature.GetType().GetField("slider");
                var holdButtonField = feature.GetType().GetField("holdButton");

                string name = nameField?.GetValue(feature) as string;
                name = name ?? "";

                bool enableIcon = enableIconField != null && (bool)enableIconField.GetValue(feature);
                Texture2D icon = enableIcon ? ResolveGuidTexture(iconField?.GetValue(feature)) : null;

                bool slider = sliderField != null && (bool)sliderField.GetValue(feature);
                bool holdButton = holdButtonField != null && (bool)holdButtonField.GetValue(feature);

                var controlType = slider ? VRCExpressionsMenu.Control.ControlType.RadialPuppet
                    : (holdButton ? VRCExpressionsMenu.Control.ControlType.Button : VRCExpressionsMenu.Control.ControlType.Toggle);

                // VRCFury's ToggleBuilder only adds a menu item when the toggle has a name or an icon
                if (name.Length == 0 && icon == null) return;

                AddOrUpdateControl(rootMenu, name, controlType, icon);
            }
            // Puppet
            else if (typeName == "Puppet")
            {
                var nameField = feature.GetType().GetField("name");
                var enableIconField = feature.GetType().GetField("enableIcon");
                var iconField = feature.GetType().GetField("icon");

                var sliderField = feature.GetType().GetField("slider");
                var stopsField = feature.GetType().GetField("stops");

                string name = nameField?.GetValue(feature) as string;
                name = name ?? ""; // VRCFury builds a Puppet even with no name

                bool enableIcon = enableIconField != null && (bool)enableIconField.GetValue(feature);
                Texture2D icon = enableIcon ? ResolveGuidTexture(iconField?.GetValue(feature)) : null;

                // VRCFury only uses the X axis if some stop has a non-zero x
                bool usesX = false;
                if (stopsField?.GetValue(feature) is System.Collections.IEnumerable stops)
                {
                    foreach (var stop in stops)
                    {
                        if (stop == null) continue;
                        var xField = stop.GetType().GetField("x");
                        if (xField != null && Convert.ToSingle(xField.GetValue(stop)) != 0f) usesX = true;
                    }
                }

                // A slider Puppet becomes a radial, but only when X is used (otherwise no menu item is created);
                // a non-slider Puppet is always a two-axis puppet
                bool slider = sliderField != null && (bool)sliderField.GetValue(feature);
                if (slider && !usesX) return;
                var controlType = slider ? VRCExpressionsMenu.Control.ControlType.RadialPuppet : VRCExpressionsMenu.Control.ControlType.TwoAxisPuppet;

                AddOrUpdateControl(rootMenu, name, controlType, icon);
            }
            // Modes
            else if (typeName == "Modes")
            {
                var nameField = feature.GetType().GetField("name");
                var modesField = feature.GetType().GetField("modes");

                string baseName = nameField?.GetValue(feature) as string ?? "Mode";
                if (modesField?.GetValue(feature) is System.Collections.IEnumerable modeList)
                {
                    int modeIndex = 1;
                    foreach (var _ in modeList)
                    {
                        string modePath = $"{baseName}/Mode {modeIndex++}";
                        AddOrUpdateControl(rootMenu, modePath, VRCExpressionsMenu.Control.ControlType.Toggle, null);
                    }
                }
            }
            // MoveMenuItem
            else if (typeName == "MoveMenuItem")
            {
                var fromPathField = feature.GetType().GetField("fromPath");
                var toPathField = feature.GetType().GetField("toPath");

                string fromPath = fromPathField?.GetValue(feature) as string;
                string toPath = toPathField?.GetValue(feature) as string;

                if (!string.IsNullOrEmpty(fromPath))
                {
                    moves.Add(Tuple.Create(fromPath, toPath ?? ""));
                }
            }
            // SetIcon
            else if (typeName == "SetIcon")
            {
                var pathField = feature.GetType().GetField("path");
                var iconField = feature.GetType().GetField("icon");

                string path = pathField?.GetValue(feature) as string;
                var icon = ResolveGuidTexture(iconField?.GetValue(feature));

                if (!string.IsNullOrEmpty(path))
                {
                    iconOverrides.Add(Tuple.Create(path, icon));
                }
            }
        }

        // Mirrors VRCFury's MenuManager.MergeMenu. `seen` maps each source menu to the target menu it was merged into
        // for the duration of one top-level call, so a second reference to the same submenu becomes a folder that
        // shares the already-built target menu instead of being expanded again (this also cuts true cycles)
        private static void MergeMenu(VRCExpressionsMenu rootMenu, string targetPath, VRCExpressionsMenu sourceMenu)
        {
            if (sourceMenu == null || sourceMenu.controls == null) return;
            var target = GetOrCreateSubmenu(rootMenu, targetPath);
            MergeMenuControls(target, sourceMenu, new Dictionary<VRCExpressionsMenu, VRCExpressionsMenu>());
        }

        private static void MergeMenuControls(VRCExpressionsMenu target, VRCExpressionsMenu sourceMenu, Dictionary<VRCExpressionsMenu, VRCExpressionsMenu> seen)
        {
            seen[sourceMenu] = target;

            // VRCFury tells same-named folders from one source menu apart with a ".dup.N" suffix (N counted per name)
            var submenuCount = new Dictionary<string, int>();

            foreach (var control in sourceMenu.controls)
            {
                if (control == null) continue;

                if (control.type == VRCExpressionsMenu.Control.ControlType.SubMenu && control.subMenu != null)
                {
                    if (seen.TryGetValue(control.subMenu, out var sharedTarget))
                    {
                        var shared = CloneControl(control);
                        shared.subMenu = sharedTarget;
                        target.controls.Add(shared);
                    }
                    else
                    {
                        int dupId = submenuCount.TryGetValue(control.name ?? "", out var prev) ? prev + 1 : 0;
                        submenuCount[control.name ?? ""] = dupId;

                        var childTarget = ResolveSubmenu(target, new[] { SingleSegment(control.name, dupId) }, true, control);
                        MergeMenuControls(childTarget, control.subMenu, seen);
                    }
                }
                else
                {
                    // VRCFury always appends a clone, even when an item of that name already exists
                    target.controls.Add(CloneControl(control));
                }
            }
        }

        private static VRCExpressionsMenu.Control CloneControl(VRCExpressionsMenu.Control source)
        {
            return new VRCExpressionsMenu.Control
            {
                name = source.name,
                icon = source.icon,
                type = source.type,
                parameter = source.parameter,
                subParameters = source.subParameters,
                value = source.value,
                labels = source.labels,
                style = source.style,
                subMenu = source.subMenu
            };
        }

        // Unescaped path segment for one folder, with VRCFury's ".dup.N" suffix for the 2nd and later same-named siblings
        private static string SingleSegment(string name, int dupId)
        {
            return (name ?? "") + (dupId > 0 ? ".dup." + dupId : "");
        }

        private static void AddOrUpdateControl(VRCExpressionsMenu rootMenu, string path, VRCExpressionsMenu.Control.ControlType type, Texture2D icon)
        {
            // Like VRCFury's NewMenuItem, a blank path still makes an item (named "") at the root
            var segments = SplitPath(path);
            if (segments.Count == 0) segments = new List<string> { "" };

            string itemName = segments[segments.Count - 1];
            string parentPath = string.Join("/", segments.Take(segments.Count - 1).Select(EscapeSlash));

            var parentMenu = GetOrCreateSubmenu(rootMenu, parentPath);

            // VRCFury's NewMenuItem always appends a new control and never touches existing items or folders
            parentMenu.controls.Add(new VRCExpressionsMenu.Control
            {
                name = itemName,
                type = type,
                icon = icon
            });
        }

        // Exactly VRCFury's MenuManager.FindControlsWithName. Rich-text names depend on it: a MoveMenuItem or SetIcon
        // path of "GoGo Loco" finds a control named "<b>GoGo Loco</b>..." through the normalised and slug matches.
        private static List<VRCExpressionsMenu.Control> FindControlsByName(VRCExpressionsMenu menu, string name, bool foldersOnly)
        {
            bool IsCandidate(VRCExpressionsMenu.Control c) =>
                c != null && (!foldersOnly || c.type == VRCExpressionsMenu.Control.ControlType.SubMenu);

            name = name ?? "";
            string normalizedName = NormalizeMenuName(name);
            var methods = new Func<string, bool>[]
            {
                other => name == other,
                other => !string.IsNullOrWhiteSpace(normalizedName) && normalizedName == NormalizeMenuName(other),
                other => !string.IsNullOrWhiteSpace(normalizedName) && MenuNameSlugs(other).Contains(normalizedName),
            };
            foreach (var matches in methods)
            {
                var found = menu.controls.Where(c => IsCandidate(c) && matches(c.name ?? "")).ToList();
                if (found.Count > 0) return found;
            }
            return new List<VRCExpressionsMenu.Control>();
        }

        private static string NormalizeMenuName(string s)
        {
            s = Regex.Replace(s.ToLower(), "<.*?>", "").Replace("\n", " ").Replace("\\n", " ");
            return Regex.Replace(s, @"\s\s+", " ").Trim();
        }

        private static string[] MenuNameSlugs(string s)
        {
            return Regex.Replace(s, "<.*?>", "`").Split('`')
                .Select(NormalizeMenuName)
                .Where(slug => !string.IsNullOrWhiteSpace(slug))
                .ToArray();
        }

        private static VRCExpressionsMenu GetOrCreateSubmenu(VRCExpressionsMenu rootMenu, string path, VRCExpressionsMenu.Control createFromControl = null)
        {
            return ResolveSubmenu(rootMenu, SplitPath(path), true, createFromControl);
        }

        private static VRCExpressionsMenu GetSubmenu(VRCExpressionsMenu rootMenu, string path)
        {
            return ResolveSubmenu(rootMenu, SplitPath(path), false, null);
        }

        // Walks a folder path like VRCFury's GetSubmenu. A "Name.dup.N" segment picks the Nth (0-based) folder control
        // called "Name"; a missing folder is created as a new sibling (cloned from createFromControl for the last segment)
        private static VRCExpressionsMenu ResolveSubmenu(VRCExpressionsMenu rootMenu, IList<string> segments, bool create, VRCExpressionsMenu.Control createFromControl)
        {
            var current = rootMenu;

            for (int i = 0; i < segments.Count; i++)
            {
                string folderName = segments[i];
                int offset = 0;
                int dupIndex = folderName.IndexOf(".dup.", StringComparison.Ordinal);
                if (dupIndex >= 0 && int.TryParse(folderName.Substring(dupIndex + 5), out int parsedOffset))
                {
                    offset = parsedOffset;
                    folderName = folderName.Substring(0, dupIndex);
                }

                var folders = FindControlsByName(current, folderName, true);
                var subControl = offset >= 0 && offset < folders.Count ? folders[offset] : null;

                if (subControl == null)
                {
                    if (!create) return null;

                    subControl = createFromControl != null && i == segments.Count - 1
                        ? CloneControl(createFromControl)
                        : new VRCExpressionsMenu.Control();
                    subControl.name = folderName;
                    subControl.type = VRCExpressionsMenu.Control.ControlType.SubMenu;
                    subControl.subMenu = null;
                    current.controls.Add(subControl);
                }

                if (subControl.subMenu == null)
                {
                    if (!create) return null;
                    subControl.subMenu = CreateMenu(folderName);
                }

                current = subControl.subMenu;
            }

            return current;
        }

        // Returns true only if some control's icon actually changed, like VRCFury's MenuManager.SetIcon
        // (that return value decides whether the SetIcon is retried after later moves)
        private static bool SetIconInMenu(VRCExpressionsMenu rootMenu, string path, Texture2D icon)
        {
            var segments = SplitPath(path);
            if (segments.Count == 0) return false;

            string itemName = segments[segments.Count - 1];
            string parentPath = string.Join("/", segments.Take(segments.Count - 1).Select(EscapeSlash));

            var parent = GetSubmenu(rootMenu, parentPath);
            if (parent == null) return false;

            // VRCFury assigns whatever icon it has (null included) once the path resolves
            bool changed = false;
            foreach (var ctrl in FindControlsByName(parent, itemName, false))
            {
                if (ctrl.icon == icon) continue;
                ctrl.icon = icon;
                changed = true;
            }
            return changed;
        }

        // Returns true when something was moved or deleted, like VRCFury's MenuManager.Move
        private static bool MoveItemInMenu(VRCExpressionsMenu rootMenu, string fromPath, string toPath)
        {
            var fromSegments = SplitPath(fromPath);
            if (fromSegments.Count == 0) return false;

            string fromName = fromSegments[fromSegments.Count - 1];
            string fromParentPath = string.Join("/", fromSegments.Take(fromSegments.Count - 1).Select(EscapeSlash));

            var fromParent = GetSubmenu(rootMenu, fromParentPath);
            if (fromParent == null) return false;

            var controlsToMove = FindControlsByName(fromParent, fromName, false);
            if (controlsToMove.Count == 0) return false;

            fromParent.controls.RemoveAll(c => controlsToMove.Contains(c));

            // A blank target (including "/" or whitespace) means delete, matching VRCFury
            var toSegments = SplitPath(toPath);
            if (toSegments.Count == 0) return true;

            string toName = toSegments[toSegments.Count - 1];
            string toParentPath = string.Join("/", toSegments.Take(toSegments.Count - 1).Select(EscapeSlash));
            string toFullPath = string.Join("/", toSegments.Select(EscapeSlash));

            foreach (var ctrl in controlsToMove)
            {
                if (ctrl.type == VRCExpressionsMenu.Control.ControlType.SubMenu && ctrl.subMenu != null)
                {
                    // Moving a folder merges its contents into the destination folder (created from it if missing)
                    GetOrCreateSubmenu(rootMenu, toFullPath, ctrl);
                    MergeMenu(rootMenu, toFullPath, ctrl.subMenu);
                }
                else
                {
                    ctrl.name = toName;
                    GetOrCreateSubmenu(rootMenu, toParentPath).controls.Add(ctrl);
                }
            }
            return true;
        }

        private static Texture2D ResolveGuidTexture(object guidWrapper)
        {
            if (guidWrapper == null) return null;
            var type = guidWrapper.GetType();

            var objRefField = type.GetField("objRef", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (objRefField?.GetValue(guidWrapper) is Texture2D tex && tex != null) return tex;

            var idField = type.GetField("id", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return LoadFromVrcfId<Texture2D>(idField?.GetValue(guidWrapper) as string);
        }

        // Mirrors VRCFury's VrcfObjectId.FromId + ToObject: ids are "guid[:fileId][|assetPath[|objectName]]",
        // fileId 0 meaning the main asset
        private static T LoadFromVrcfId<T>(string id) where T : UnityEngine.Object
        {
            if (string.IsNullOrWhiteSpace(id)) return null;

            var guidPart = id.Split('|')[0].Split(':');
            string guid = guidPart[0];
            long fileId = 0;
            if (guidPart.Length >= 2) long.TryParse(guidPart[1], out fileId);
            if (string.IsNullOrWhiteSpace(guid)) return null;

            string assetPath = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(assetPath)) return null;

            if (fileId != 0)
            {
                foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(assetPath))
                {
                    if (!(asset is T t)) continue;
                    if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out var assetGuid, out long assetFileId)) continue;
                    if (assetGuid == guid && assetFileId == fileId) return t;
                }
            }

            // VRCFury falls back to the main asset when the fileId doesn't match (it can change on reimport)
            return AssetDatabase.LoadMainAssetAtPath(assetPath) as T;
        }

        private static VRCExpressionsMenu ResolveGuidMenu(object guidWrapper)
        {
            if (guidWrapper == null) return null;
            var type = guidWrapper.GetType();

            var objRefField = type.GetField("objRef", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (objRefField?.GetValue(guidWrapper) is VRCExpressionsMenu menu && menu != null) return menu;

            var idField = type.GetField("id", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return LoadFromVrcfId<VRCExpressionsMenu>(idField?.GetValue(guidWrapper) as string);
        }

        // Exactly VRCFury's MenuManager.SplitPath: no trimming and empty segments are kept, so "Folder/" is an
        // item named "" inside "Folder", not "Folder" itself
        private static List<string> SplitPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return new List<string>();
            return path
                .Replace("\\/", "REALSLASH")
                .Split('/')
                .Select(s => s.Replace("REALSLASH", "/"))
                .ToList();
        }

        #endregion

        #region Menu Traversal

        // Safety caps so a heavily shared submenu graph can't blow up the item list or hang the editor
        private const int MaxTraverseDepth = 32;
        private const int MaxTraverseItems = 10000;
        private int traverseItemBudget;
        private bool traverseCapWarned;

        // `visited` holds only the menus on the current recursion path: a submenu shared by several folders is
        // listed under every folder path that reaches it, while true cycles are still cut off
        private void TraverseMenu(VRCExpressionsMenu menu, string parentPath, int depth, HashSet<VRCExpressionsMenu> visited)
        {
            traverseItemBudget = MaxTraverseItems;
            traverseCapWarned = false;
            TraverseMenuCore(menu, parentPath, depth, visited);
        }

        private void TraverseMenuCore(VRCExpressionsMenu menu, string parentPath, int depth, HashSet<VRCExpressionsMenu> visited)
        {
            if (menu == null || menu.controls == null || !visited.Add(menu)) return;
            try
            {
                if (depth > MaxTraverseDepth)
                {
                    WarnTraverseCap($"menu is nested deeper than {MaxTraverseDepth} levels");
                    return;
                }

                foreach (var control in menu.controls)
                {
                    if (control == null) continue;

                    if (traverseItemBudget <= 0)
                    {
                        WarnTraverseCap($"more than {MaxTraverseItems} menu items");
                        return;
                    }
                    traverseItemBudget--;

                    string escapedName = EscapeSlash(control.name);
                    string currentPath = string.IsNullOrEmpty(parentPath) ? escapedName : $"{parentPath}/{escapedName}";

                    var entry = new MenuItemEntry
                    {
                        fullPath = currentPath,
                        itemName = control.name,
                        parentPath = parentPath,
                        depth = depth,
                        controlType = control.type,
                        originalIcon = control.icon,
                        overrideIcon = null,
                        isSubMenu = control.type == VRCExpressionsMenu.Control.ControlType.SubMenu && control.subMenu != null
                    };

                    flatItems.Add(entry);

                    // The folder's own path (used by SetIcon) stays plain, but items inside a duplicate
                    // folder are reached through the ".dup.N" form
                    string childPath = currentPath;
                    if (control.type == VRCExpressionsMenu.Control.ControlType.SubMenu)
                    {
                        // N is this folder's position among the folders VRCFury's name matching finds for its
                        // name, which is exactly how a "Name.dup.N" segment is resolved
                        int dupId = FindControlsByName(menu, control.name, true).IndexOf(control);
                        if (dupId > 0) childPath = currentPath + ".dup." + dupId;
                    }
                    entry.treePath = childPath;

                    if (entry.isSubMenu && control.subMenu != null)
                    {
                        TraverseMenuCore(control.subMenu, childPath, depth + 1, visited);
                    }
                }
            }
            finally
            {
                visited.Remove(menu);
            }
        }

        private void WarnTraverseCap(string reason)
        {
            if (traverseCapWarned) return;
            traverseCapWarned = true;
            Debug.LogWarning($"[Icon Override Generator] Menu listing was cut short: {reason}. Some items are not listed.");
        }

        #endregion

        #region Auto Match & Overrides

        private void AutoMatchIconsFromFolder(string folderPath)
        {
            if (string.IsNullOrEmpty(folderPath) || !AssetDatabase.IsValidFolder(folderPath))
            {
                EditorUtility.DisplayDialog("Invalid Folder", "Please select a folder inside this project's Assets folder that contains texture icons.", "OK");
                return;
            }

            string[] guids = AssetDatabase.FindAssets("t:Texture2D", new[] { folderPath });
            if (guids.Length == 0)
            {
                EditorUtility.DisplayDialog("No Textures Found", $"No Texture2D assets found in {folderPath}.", "OK");
                return;
            }

            var textures = new List<Tuple<string[], Texture2D>>();
            foreach (var g in guids)
            {
                string assetPath = AssetDatabase.GUIDToAssetPath(g);
                var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
                if (tex == null) continue;

                // A filename that is only noise words (e.g. "Icon_") has nothing to match on
                var words = MatchWords(Path.GetFileNameWithoutExtension(assetPath));
                if (words.Length == 0) continue;

                textures.Add(Tuple.Create(words, tex));
            }

            int matchCount = 0;
            int skippedCount = 0;
            int ambiguousCount = 0;
            var assignedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in flatItems)
            {
                // Rows sharing a path were already given the icon together by SetOverrideForPath
                if (assignedPaths.Contains(item.fullPath ?? "")) continue;

                // Never replace an icon the user already picked or loaded
                if (item.overrideIcon != null)
                {
                    skippedCount++;
                    continue;
                }

                var itemWords = MatchWords(item.itemName);
                if (itemWords.Length == 0) continue;

                var match = FindBestIconMatch(textures, itemWords, out bool ambiguous);
                if (ambiguous) ambiguousCount++;

                if (match != null)
                {
                    SetOverrideForPath(item.fullPath, match);
                    assignedPaths.Add(item.fullPath ?? "");
                    matchCount++;
                }
            }

            string skippedNote = skippedCount > 0 ? $"\n\n{skippedCount} item(s) that already had an override were left unchanged." : "";
            string ambiguousNote = ambiguousCount > 0 ? $"\n\n{ambiguousCount} item(s) had more than one equally good match and were left for you to pick." : "";
            EditorUtility.DisplayDialog("Auto-Match Complete 🎉", $"Matched and assigned {matchCount} icons out of {flatItems.Count} menu items.{skippedNote}{ambiguousNote}", "Great!");
        }

        // Returns the one best texture for the item, or null. ambiguous is set when several textures tied
        // for best, in which case nothing is returned rather than guessing.
        private static Texture2D FindBestIconMatch(List<Tuple<string[], Texture2D>> textures, string[] itemWords, out bool ambiguous)
        {
            ambiguous = false;
            string itemJoined = string.Concat(itemWords);

            // 1. Same words, then the same text once spaces are removed ("HairClip" vs "hair_clip")
            var exact = textures.Where(t => t.Item1.SequenceEqual(itemWords)).ToList();
            if (exact.Count == 0) exact = textures.Where(t => string.Concat(t.Item1) == itemJoined).ToList();
            if (exact.Count > 0)
            {
                ambiguous = exact.Count > 1;
                return ambiguous ? null : exact[0].Item2;
            }

            // 2. Whole-word containment either way, preferring the fewest extra words.
            //    Whole words stop "x" matching "Max" or "army" matching "Arm".
            var partial = textures
                .Where(t => ContainsAllWords(t.Item1, itemWords) || ContainsAllWords(itemWords, t.Item1))
                .Select(t => new { t.Item2, extra = Math.Abs(t.Item1.Length - itemWords.Length) })
                .ToList();
            if (partial.Count == 0) return null;

            int best = partial.Min(p => p.extra);
            var top = partial.Where(p => p.extra == best).ToList();
            ambiguous = top.Count > 1;
            return ambiguous ? null : top[0].Item2;
        }

        private static string[] MatchWords(string input)
        {
            // VRCFury labels can be rich text with a description underneath ("<b>GoGo Loco</b>\n<size=20>..."):
            // drop the tags and match on the first line, so tag names and description words don't become match words
            string text = Regex.Replace(input ?? "", "<.*?>", " ").Replace("\\n", "\n");
            string firstLine = text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "";

            var words = CleanStringForMatch(firstLine).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return words.Length > 0 ? words : CleanStringForMatch(text).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static bool ContainsAllWords(string[] haystack, string[] needles)
        {
            return needles.Length > 0 && needles.All(n => haystack.Contains(n));
        }

        private static string CleanStringForMatch(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";

            // Split into words before lowercasing: separators, camelCase, letter/digit and acronym boundaries
            // ("HairClip2" -> "hair clip 2", "UIButton" -> "ui button")
            var sb = new System.Text.StringBuilder(input.Length + 8);
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (!char.IsLetterOrDigit(c))
                {
                    sb.Append(' ');
                    continue;
                }

                if (i > 0 && char.IsLetterOrDigit(input[i - 1]))
                {
                    char p = input[i - 1];
                    bool boundary =
                        (char.IsLower(p) && char.IsUpper(c)) ||
                        (char.IsDigit(p) != char.IsDigit(c)) ||
                        (char.IsUpper(p) && char.IsUpper(c) && i + 1 < input.Length && char.IsLower(input[i + 1]));
                    if (boundary) sb.Append(' ');
                }
                sb.Append(char.ToLowerInvariant(c));
            }

            var words = sb.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            // Drop common icon noise words anywhere, but never strip a name down to nothing
            string[] noise = { "icon", "icons", "toggle", "toggles", "menu", "vrc", "btn", "button", "tex", "texture" };
            var kept = words.Where(w => !noise.Contains(w)).ToArray();
            return string.Join(" ", kept.Length > 0 ? kept : words);
        }

        private string GetTargetPrefabPath()
        {
            string cleanFileName = (prefabFileName ?? "").Trim();
            if (string.IsNullOrEmpty(cleanFileName))
            {
                cleanFileName = targetAvatar != null ? $"{targetAvatar.gameObject.name}_IconOverrides.prefab" : "Avatar_IconOverrides.prefab";
            }
            if (!cleanFileName.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                cleanFileName += ".prefab";

            // Avatar names can contain characters a file name can't (":", "?", "/" ...)
            var invalid = Path.GetInvalidFileNameChars();
            cleanFileName = new string(cleanFileName.Select(c => invalid.Contains(c) ? '_' : c).ToArray());

            string folder = (outputFolderPath ?? "").Trim().Replace("\\", "/").TrimEnd('/');
            return $"{folder}/{cleanFileName}";
        }

        private Dictionary<string, Texture2D> ExtractOverridesFromObject(GameObject source)
        {
            var result = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
            if (source == null) return result;

            InitVRCFuryReflection();
            if (_vrcfuryType == null || _setIconType == null) return result;

            var vrcfComponents = source.GetComponentsInChildren(_vrcfuryType, true);
            var contentField = _vrcfuryType.GetField("content");

            foreach (var comp in vrcfComponents)
            {
                var content = contentField?.GetValue(comp);
                if (content == null || content.GetType() != _setIconType) continue;

                var pathField = _setIconType.GetField("path");
                var iconField = _setIconType.GetField("icon");

                string path = pathField?.GetValue(content) as string;
                var icon = ResolveGuidTexture(iconField?.GetValue(content));

                if (!string.IsNullOrEmpty(path) && icon != null)
                {
                    result[path] = icon;
                }
            }

            return result;
        }

        private void LoadFromExistingObject(GameObject source)
        {
            if (source == null) return;

            var loadedOverrides = ExtractOverridesFromObject(source);
            if (loadedOverrides.Count == 0)
            {
                EditorUtility.DisplayDialog("No Overrides Found", $"No valid VRCFury Override Menu Icon components found on '{source.name}'.", "OK");
                return;
            }

            int count = 0;
            foreach (var kvp in loadedOverrides)
            {
                // Loading an override brings back an item the user had removed or cleared
                removedPaths.RemoveAll(p => string.Equals(p, kvp.Key, StringComparison.OrdinalIgnoreCase));
                clearedPaths.RemoveAll(p => string.Equals(p, kvp.Key, StringComparison.OrdinalIgnoreCase));

                if (flatItems.Any(i => string.Equals(i.fullPath, kvp.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    SetOverrideForPath(kvp.Key, kvp.Value);
                }
                else
                {
                    // Preserve override from prefab even if not currently on this avatar
                    flatItems.Add(CreatePreservedEntry(kvp.Key, kvp.Value));
                }
                count++;
            }

            EditorUtility.DisplayDialog("Loaded Overrides", $"Loaded {count} icon override(s) from '{source.name}'.", "OK");
        }

        private void ClearAllOverrides()
        {
            foreach (var path in flatItems.Select(i => i.fullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            {
                SetOverrideForPath(path, null);
            }
        }

        #endregion

        #region Prefab Generation

        private void GenerateIconPrefab()
        {
            InitVRCFuryReflection();

            if (_vrcfuryType == null || _setIconType == null)
            {
                EditorUtility.DisplayDialog("Error", "VRCFury is required to create icon override components, but VRCFury types could not be found.", "OK");
                return;
            }

            // Prefabs can only be saved inside the project's Assets folder
            string folder = (outputFolderPath ?? "").Trim().Replace("\\", "/").TrimEnd('/');
            if (!IsInsideAssets(folder))
            {
                EditorUtility.DisplayDialog("Invalid Output Folder", "The output folder must be inside this project's Assets folder (for example Assets/_IconOverrides).", "OK");
                return;
            }
            outputFolderPath = folder;

            string fullPrefabPath = GetTargetPrefabPath();
            bool isExistingPrefab = File.Exists(fullPrefabPath);

            var removed = new HashSet<string>(removedPaths, StringComparer.OrdinalIgnoreCase);
            var cleared = new HashSet<string>(clearedPaths, StringComparer.OrdinalIgnoreCase);

            // A row with no override that the user never cleared just hasn't been loaded from this prefab yet
            // (e.g. the Prefab Name changed after the scan), so load it first rather than deleting its SetIcon
            int loadedFromPrefab = 0;
            if (isExistingPrefab)
            {
                var diskOverrides = ExtractOverridesFromObject(AssetDatabase.LoadAssetAtPath<GameObject>(fullPrefabPath));
                foreach (var kvp in diskOverrides)
                {
                    if (removed.Contains(kvp.Key) || cleared.Contains(kvp.Key)) continue;
                    var rows = flatItems.Where(i => string.Equals(i.fullPath, kvp.Key, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (rows.Count == 0 || rows.Any(i => i.overrideIcon != null)) continue;
                    SetOverrideForPath(kvp.Key, kvp.Value);
                    loadedFromPrefab++;
                }
            }

            // One SetIcon per distinct path: VRCFury applies it to every control with that name
            var overridesByPath = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
            var overrideOrder = new List<string>();
            foreach (var i in flatItems)
            {
                if (i.overrideIcon == null || overridesByPath.ContainsKey(i.fullPath)) continue;
                overridesByPath[i.fullPath] = i.overrideIcon;
                overrideOrder.Add(i.fullPath);
            }

            // With no overrides there is nothing to create, but an existing prefab can still be updated
            // (cleared and removed rows then have their SetIcons dropped)
            if (overridesByPath.Count == 0 && !isExistingPrefab)
            {
                EditorUtility.DisplayDialog("No Overrides Set", "None of the menu items have an override icon assigned yet. Please assign at least one icon.", "OK");
                return;
            }

            // Ensure destination directory exists
            if (!AssetDatabase.IsValidFolder(outputFolderPath))
            {
                Directory.CreateDirectory(outputFolderPath);
                AssetDatabase.Refresh();
            }

            int keptUnlisted = 0;
            var removedMissingTexture = new List<string>();

            GameObject targetGO = null;

            try
            {
                if (isExistingPrefab)
                {
                    // Non-destructively load existing prefab to preserve all other components & parameters!
                    targetGO = PrefabUtility.LoadPrefabContents(fullPrefabPath);

                    // Clean up SetIcon components on the root and on children (loading reads both)
                    var contentField = _vrcfuryType.GetField("content");
                    var pathField = _setIconType.GetField("path");
                    var iconField = _setIconType.GetField("icon");
                    foreach (var vf in targetGO.GetComponentsInChildren(_vrcfuryType, true))
                    {
                        var content = contentField?.GetValue(vf);
                        if (content == null || content.GetType() != _setIconType) continue;

                        string path = pathField?.GetValue(content) as string ?? "";
                        bool iconResolves = ResolveGuidTexture(iconField?.GetValue(content)) != null;

                        bool delete;
                        if (removed.Contains(path) || cleared.Contains(path) || overridesByPath.ContainsKey(path))
                        {
                            // Removed, cleared, or replaced by the list's override
                            delete = true;
                        }
                        else if (!iconResolves)
                        {
                            // VRCFury would apply it with a null icon and blank the item in game
                            delete = true;
                        }
                        else
                        {
                            delete = false;
                            keptUnlisted++;
                        }

                        // A missing texture that nothing replaces is something the user has to reassign
                        if (delete && !iconResolves && !removed.Contains(path) && !overridesByPath.ContainsKey(path))
                            removedMissingTexture.Add(path);

                        if (delete) DestroyImmediate(vf);
                    }
                }
                else
                {
                    string goName = Path.GetFileNameWithoutExtension(fullPrefabPath);
                    targetGO = new GameObject(goName);
                }

                // Add / update all configured icon overrides
                foreach (var overridePath in overrideOrder)
                {
                    var overrideTex = overridesByPath[overridePath];
                    var vrcfComponent = targetGO.AddComponent(_vrcfuryType);
                    var so = new SerializedObject(vrcfComponent);
                    var contentProp = so.FindProperty("content");

                    var setIconInstance = Activator.CreateInstance(_setIconType);
                    contentProp.managedReferenceValue = setIconInstance;
                    so.ApplyModifiedProperties();

                    var pathProp = so.FindProperty("content.path");
                    if (pathProp != null) pathProp.stringValue = overridePath;

                    var iconObjProp = so.FindProperty("content.icon.objRef");
                    if (iconObjProp != null) iconObjProp.objectReferenceValue = overrideTex;

                    var idProp = so.FindProperty("content.icon.id");
                    if (idProp != null)
                    {
                        string guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(overrideTex));
                        idProp.stringValue = guid;
                    }

                    so.ApplyModifiedProperties();
                }

                // Save Prefab Asset
                GameObject savedPrefab = PrefabUtility.SaveAsPrefabAsset(targetGO, fullPrefabPath);
                if (savedPrefab == null)
                {
                    EditorUtility.DisplayDialog("Save Failed", $"Unity could not save the prefab at:\n{fullPrefabPath}\n\nSee the Console for details.", "OK");
                    return;
                }

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();

                // Optional Texture Optimization. The prefab is already saved, so a failure here is only a warning.
                string optimizeWarning = null;
                var optimizeResult = new TextureOptimizeResult();
                if (optimizeTexturesOnGenerate)
                {
                    try
                    {
                        OptimizeAssignedTextures(overridesByPath.Values.Distinct().ToList(), optimizeResult);
                    }
                    catch (Exception optEx)
                    {
                        Debug.LogException(optEx);
                        optimizeWarning = $"Texture optimisation failed ({optEx.Message}). The prefab was saved; see the Console for details.";
                    }
                }

                EditorGUIUtility.PingObject(savedPrefab);
                Selection.activeObject = savedPrefab;

                string message = $"Icon Override Prefab saved with {overridesByPath.Count} icon override(s) from the list.";
                if (isExistingPrefab) message += "\n\nOther components on the prefab were left unchanged.";
                if (loadedFromPrefab > 0) message += $"\n\n{loadedFromPrefab} override(s) already in this prefab were loaded into the list first and kept.";
                if (keptUnlisted > 0) message += $"\n\n{keptUnlisted} icon override(s) for menu paths not in the list were kept.";
                if (removedMissingTexture.Count > 0)
                {
                    message += $"\n\nRemoved {removedMissingTexture.Count} override(s) whose texture is missing - reassign:\n- "
                        + string.Join("\n- ", removedMissingTexture.Take(10))
                        + (removedMissingTexture.Count > 10 ? "\n..." : "");
                }
                if (optimizeResult.changed.Count > 0)
                {
                    // Import settings are per texture, so anything else using these textures sees the change too
                    message += $"\n\nOptimised import settings on {optimizeResult.changed.Count} texture(s) (shared by anything else that uses them):\n- "
                        + string.Join("\n- ", optimizeResult.changed.Take(10))
                        + (optimizeResult.changed.Count > 10 ? "\n..." : "");
                }
                if (optimizeResult.skipped.Count > 0)
                {
                    message += $"\n\nLeft {optimizeResult.skipped.Count} texture(s) unoptimised (not a Default/Sprite/GUI texture, or not under Assets):\n- "
                        + string.Join("\n- ", optimizeResult.skipped.Take(10))
                        + (optimizeResult.skipped.Count > 10 ? "\n..." : "");
                }
                if (optimizeWarning != null) message += $"\n\nWarning: {optimizeWarning}";
                message += $"\n\nSaved at:\n{fullPrefabPath}";
                EditorUtility.DisplayDialog("Success! 🎉", message, "Awesome!");
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                EditorUtility.DisplayDialog("Generate Failed", $"Could not generate the icon override prefab:\n{ex.Message}", "OK");
            }
            finally
            {
                if (isExistingPrefab && targetGO != null)
                {
                    PrefabUtility.UnloadPrefabContents(targetGO);
                }
                else if (targetGO != null)
                {
                    DestroyImmediate(targetGO);
                }
            }
        }

        private class TextureOptimizeResult
        {
            public readonly List<string> changed = new List<string>();
            public readonly List<string> skipped = new List<string>();
        }

        private void OptimizeAssignedTextures(List<Texture2D> textures, TextureOptimizeResult result)
        {
            if (textures == null || textures.Count == 0) return;

            int modified = 0;
            foreach (var tex in textures)
            {
                string path = AssetDatabase.GetAssetPath(tex);
                if (string.IsNullOrEmpty(path)) continue;

                var importer = AssetImporter.GetAtPath(path) as TextureImporter;
                if (importer == null) continue;

                // Only colour icon-type textures: crunching a normal map, lightmap or single-channel mask breaks it,
                // and textures in packages are read-only (or would be overwritten by the next package update)
                bool iconType = importer.textureType == TextureImporterType.Default
                    || importer.textureType == TextureImporterType.Sprite
                    || importer.textureType == TextureImporterType.GUI;
                if (!iconType || !path.StartsWith("Assets/", StringComparison.Ordinal))
                {
                    result.skipped.Add(path);
                    continue;
                }

                bool changed = false;
                if (importer.mipmapEnabled)
                {
                    importer.mipmapEnabled = false;
                    changed = true;
                }

                bool hasAlpha = importer.DoesSourceTextureHaveAlpha();

                // Android Settings (128 max, ETC2 Crunched)
                var androidSettings = importer.GetPlatformTextureSettings("Android");
                var targetAndroidFormat = hasAlpha ? TextureImporterFormat.ETC2_RGBA8Crunched : TextureImporterFormat.ETC_RGB4Crunched;
                if (!androidSettings.overridden || androidSettings.maxTextureSize != 128 || androidSettings.format != targetAndroidFormat)
                {
                    androidSettings.overridden = true;
                    androidSettings.maxTextureSize = 128;
                    androidSettings.format = targetAndroidFormat;
                    androidSettings.compressionQuality = 50;
                    importer.SetPlatformTextureSettings(androidSettings);
                    changed = true;
                }

                // iOS Settings (128 max, ASTC 6x6)
                var iosSettings = importer.GetPlatformTextureSettings("iPhone");
                if (!iosSettings.overridden || iosSettings.maxTextureSize != 128 || iosSettings.format != TextureImporterFormat.ASTC_6x6)
                {
                    iosSettings.overridden = true;
                    iosSettings.maxTextureSize = 128;
                    iosSettings.format = TextureImporterFormat.ASTC_6x6;
                    importer.SetPlatformTextureSettings(iosSettings);
                    changed = true;
                }

                // Standalone (PC) Settings (256 max, DXT Crunched)
                var pcSettings = importer.GetPlatformTextureSettings("Standalone");
                var targetPCFormat = hasAlpha ? TextureImporterFormat.DXT5Crunched : TextureImporterFormat.DXT1Crunched;
                if (!pcSettings.overridden || pcSettings.maxTextureSize != 256 || pcSettings.format != targetPCFormat)
                {
                    pcSettings.overridden = true;
                    pcSettings.maxTextureSize = 256;
                    pcSettings.format = targetPCFormat;
                    pcSettings.compressionQuality = 75;
                    importer.SetPlatformTextureSettings(pcSettings);
                    changed = true;
                }

                if (changed)
                {
                    importer.SaveAndReimport();
                    modified++;
                    result.changed.Add(path);
                }
            }

            if (modified > 0)
            {
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
            }
        }

        #endregion

        #region Helpers

        private List<MenuItemEntry> GetFilteredItems()
        {
            var result = new List<MenuItemEntry>();
            string search = (searchFilter ?? "").Trim().ToLower();

            // Collapsed folders only hide their contents in the plain tree view; a search or filter
            // shows every match so nothing is hidden behind a closed folder
            bool applyFolding = currentFilter == FilterMode.All && string.IsNullOrEmpty(search);
            var foldersByPath = new Dictionary<string, MenuItemEntry>(StringComparer.OrdinalIgnoreCase);
            if (applyFolding)
            {
                foreach (var i in flatItems)
                {
                    // Keyed by treePath, which is what children carry as parentPath
                    if (i.isSubMenu && !foldersByPath.ContainsKey(GetTreePath(i))) foldersByPath[GetTreePath(i)] = i;
                }
            }

            foreach (var item in flatItems)
            {
                if (applyFolding && IsInsideCollapsedFolder(item, foldersByPath)) continue;

                // Filter Mode check
                if (currentFilter == FilterMode.OverriddenOnly && item.overrideIcon == null) continue;
                if (currentFilter == FilterMode.MissingOnly && (item.originalIcon != null || item.overrideIcon != null)) continue;
                if (currentFilter == FilterMode.SubmenusOnly && !item.isSubMenu) continue;

                // Search Filter check
                if (!string.IsNullOrEmpty(search))
                {
                    bool matchName = item.itemName != null && item.itemName.ToLower().Contains(search);
                    bool matchPath = item.fullPath != null && item.fullPath.ToLower().Contains(search);
                    if (!matchName && !matchPath) continue;
                }

                result.Add(item);
            }

            return result;
        }

        private void SetAllFoldersExpanded(bool expanded)
        {
            foreach (var item in flatItems)
            {
                item.isFolderExpanded = expanded;
            }
        }

        private static string GetControlTypeShortLabel(VRCExpressionsMenu.Control.ControlType type)
        {
            switch (type)
            {
                case VRCExpressionsMenu.Control.ControlType.Button: return "Button";
                case VRCExpressionsMenu.Control.ControlType.Toggle: return "Toggle";
                case VRCExpressionsMenu.Control.ControlType.SubMenu: return "SubMenu";
                case VRCExpressionsMenu.Control.ControlType.TwoAxisPuppet: return "TwoAxis";
                case VRCExpressionsMenu.Control.ControlType.FourAxisPuppet: return "FourAxis";
                case VRCExpressionsMenu.Control.ControlType.RadialPuppet: return "Radial";
                default: return type.ToString();
            }
        }

        private static bool IsInsideCollapsedFolder(MenuItemEntry item, Dictionary<string, MenuItemEntry> foldersByPath)
        {
            string parentPath = item.parentPath;
            // Depth bound guards against a malformed path pointing back at itself
            for (int guard = 0; !string.IsNullOrEmpty(parentPath) && guard < 64; guard++)
            {
                if (!foldersByPath.TryGetValue(parentPath, out var folder)) return false;
                if (!folder.isFolderExpanded) return true;
                parentPath = folder.parentPath;
            }
            return false;
        }

        // The path this entry's children use as their parentPath (differs from fullPath for ".dup.N" folders);
        // entries serialized before treePath existed fall back to fullPath
        private static string GetTreePath(MenuItemEntry item)
        {
            return string.IsNullOrEmpty(item.treePath) ? item.fullPath : item.treePath;
        }

        // The same fullPath can be on several rows, but VRCFury applies one SetIcon to every control with that
        // name, so an override is always set on all of them together
        // Setting null records a clear (so a scan or generate won't refill it from the prefab); setting an icon undoes that
        private void SetOverrideForPath(string fullPath, Texture2D icon)
        {
            foreach (var i in flatItems)
            {
                if (string.Equals(i.fullPath, fullPath, StringComparison.OrdinalIgnoreCase)) i.overrideIcon = icon;
            }

            clearedPaths.RemoveAll(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase));
            if (icon == null) clearedPaths.Add(fullPath);
        }

        private void AddRemovedPath(string path)
        {
            if (!removedPaths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase))) removedPaths.Add(path);
        }

        private void RemoveMenuItem(MenuItemEntry item)
        {
            if (item == null) return;

            RemoveRowsAndDescendants(new List<MenuItemEntry> { item });

            scanStatusMessage = flatItems.Count == 0
                ? "Every item was removed from the list. Click 'Scan / Read Avatar Menus' to load the menu again."
                : $"{flatItems.Count} menu item(s) in the list ({removedPaths.Count} removed path(s) will have their overrides dropped on generate).";
            scanStatusType = MessageType.Info;
            Repaint();
        }

        // Removes the given rows, every other row on the same path (they share one SetIcon, so they can't be kept
        // apart) and everything inside any removed folder, ".dup.N" siblings included. All their paths are
        // remembered so a rescan leaves them out and generating drops their SetIcons.
        private void RemoveRowsAndDescendants(List<MenuItemEntry> rows)
        {
            var paths = new HashSet<string>(rows.Select(r => r.fullPath), StringComparer.OrdinalIgnoreCase);
            var toRemove = new HashSet<MenuItemEntry>(flatItems.Where(i => paths.Contains(i.fullPath)));

            // Children carry their folder's treePath as parentPath, so walk down level by level
            var folderTrees = new HashSet<string>(toRemove.Where(i => i.isSubMenu).Select(GetTreePath), StringComparer.OrdinalIgnoreCase);
            bool added = true;
            while (added)
            {
                added = false;
                foreach (var i in flatItems)
                {
                    if (toRemove.Contains(i) || !folderTrees.Contains(i.parentPath ?? "")) continue;
                    toRemove.Add(i);
                    if (i.isSubMenu) folderTrees.Add(GetTreePath(i));
                    added = true;
                }
            }

            foreach (var r in toRemove) AddRemovedPath(r.fullPath);
            flatItems.RemoveAll(toRemove.Contains);
        }

        private static bool IsInsideAssets(string projectPath)
        {
            if (projectPath != "Assets" && !projectPath.StartsWith("Assets/", StringComparison.Ordinal)) return false;

            // "Assets/../x" would climb out of the project
            foreach (var segment in projectPath.Split('/'))
            {
                if (segment == ".." || segment == ".") return false;
            }
            return true;
        }

        // Returns the picked folder as a project path ("Assets/..."), or null if cancelled or outside Assets
        private static string BrowseForProjectFolder(string title)
        {
            string selected = EditorUtility.OpenFolderPanel(title, "Assets", "");
            if (string.IsNullOrEmpty(selected)) return null;

            selected = selected.Replace("\\", "/").TrimEnd('/');
            string dataPath = Application.dataPath.Replace("\\", "/").TrimEnd('/');

            // Compare against "<dataPath>/" so a sibling like "AssetsOld" isn't mistaken for Assets
            if (string.Equals(selected, dataPath, StringComparison.OrdinalIgnoreCase))
                return "Assets";
            if (selected.StartsWith(dataPath + "/", StringComparison.OrdinalIgnoreCase))
                return "Assets" + selected.Substring(dataPath.Length);

            EditorUtility.DisplayDialog("Folder Outside Project", "Please pick a folder inside this project's Assets folder.", "OK");
            return null;
        }

        private static string EscapeSlash(string str)
        {
            return str?.Replace("/", "\\/") ?? "";
        }

        #endregion
    }
}
