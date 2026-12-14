#if UNITY_6000_3_OR_NEWER
using System;
using System.Reflection;
using HarmonyLib;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace LenzDev.EditorCustomizer
{
    /// <summary>
    /// Gives the main toolbar some breathing room above the docked panels. Unity fixes the
    /// toolbar's height in code, so after the main view has placed its parts, the toolbar is made
    /// a little taller and the panels below start that much lower.
    /// Uses Unity's internal main view; if it changes, the toolbar keeps its normal height.
    /// </summary>
    [InitializeOnLoad]
    internal static class MainToolbarSpacing
    {
        private const string PrefKey = "LenzDev_ToolbarSpacing";
        private const string MenuPath = "Tools/LenzDev/Editor Enhancer/Toolbar Spacing";
        private const string HarmonyId = "com.lenzdev.unity-editor-enhancer.toolbarspacing";
        private const float ExtraHeight = 6f;
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly Type MainViewType = typeof(Editor).Assembly.GetType("UnityEditor.MainView");
        private static PropertyInfo _children;
        private static PropertyInfo _position;
        private static double _nextScan;

        static MainToolbarSpacing()
        {
            try
            {
                Type view = typeof(Editor).Assembly.GetType("UnityEditor.View");
                _children = view?.GetProperty("children", Any);
                _position = view?.GetProperty("position", Any);
                MethodInfo setPosition = MainViewType?.GetMethod("SetPosition", Any | BindingFlags.DeclaredOnly);
                if (_children == null || _position == null || setPosition == null)
                    throw new Exception("Unity's main view layout was not found.");

                var harmony = new Harmony(HarmonyId);
                harmony.UnpatchAll(HarmonyId);
                harmony.Patch(setPosition, postfix: new HarmonyMethod(typeof(MainToolbarSpacing), nameof(SetPositionPostfix)));
                AssemblyReloadEvents.beforeAssemblyReload += () => harmony.UnpatchAll(HarmonyId);
                EditorApplication.delayCall += Relayout;
                EditorApplication.update += Tick;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[Editor Enhancer] Toolbar spacing is not available in this Unity version: " + e.Message);
            }
        }

        /// <summary>On by default; applied as soon as it changes.</summary>
        internal static bool Enabled
        {
            get => EditorPrefs.GetBool(PrefKey, true);
            set
            {
                EditorPrefs.SetBool(PrefKey, value);
                Relayout();
                PadToolbar();
            }
        }

        // Unity can rebuild the toolbar, so its padding is re-checked on a timer.
        private static void Tick()
        {
            if (EditorApplication.timeSinceStartup < _nextScan)
                return;

            _nextScan = EditorApplication.timeSinceStartup + 0.5;
            PadToolbar();
        }

        // The added height stays empty around the content, so everything on the toolbar keeps the
        // size it has at the normal height.
        private static void PadToolbar()
        {
            EditorWindow toolbar = FindToolbar();
            if (toolbar == null)
                return;

            // With the window buttons on the toolbar, their handle band already pads the top;
            // otherwise the added height is shared between top and bottom.
            VisualElement root = toolbar.rootVisualElement;
#if UNITY_EDITOR_WIN
            bool bandOnTop = WindowsTitleBarInToolbar.Enabled;
#else
            const bool bandOnTop = false;
#endif
            float bottom = bandOnTop ? ExtraHeight : ExtraHeight / 2f;
            if (!Enabled)
                root.style.paddingBottom = StyleKeyword.Null;
            else if (root.style.paddingBottom.value.value != bottom)
                root.style.paddingBottom = bottom;

            if (bandOnTop)
                return;
            if (!Enabled)
                root.style.paddingTop = StyleKeyword.Null;
            else if (root.style.paddingTop.value.value != bottom)
                root.style.paddingTop = bottom;
        }

        private static EditorWindow FindToolbar()
        {
            Type type = typeof(Editor).Assembly.GetType("UnityEditor.MainToolbarWindow");
            if (type == null)
                return null;

            UnityEngine.Object[] windows = Resources.FindObjectsOfTypeAll(type);
            return windows.Length > 0 ? windows[0] as EditorWindow : null;
        }

        [MenuItem(MenuPath, priority = 103)]
        private static void Toggle()
        {
            Enabled = !Enabled;
        }

        [MenuItem(MenuPath, true)]
        private static bool ToggleValidate()
        {
            Menu.SetChecked(MenuPath, Enabled);
            return true;
        }

        // Has the main view lay itself out again, which runs the postfix (or, when off, drops it).
        private static void Relayout()
        {
            if (MainViewType == null || _position == null)
                return;

            foreach (UnityEngine.Object view in Resources.FindObjectsOfTypeAll(MainViewType))
                _position.DeclaringType.GetMethod("SetPosition", Any)?.Invoke(view, new[] { _position.GetValue(view) });
        }

        // Unity lays the parts out from scratch on every call, so the adjustment never adds up.
        private static void SetPositionPostfix(object __instance)
        {
            if (!Enabled)
                return;

            // Toolbar, docked panels, status bar. Other arrangements (fullscreen) are left alone.
            if (!(_children.GetValue(__instance) is Array parts) || parts.Length < 3
                || parts.GetValue(0).GetType().Name != "Toolbar")
                return;

            var toolbar = (Rect)_position.GetValue(parts.GetValue(0));
            var panels = (Rect)_position.GetValue(parts.GetValue(1));
            toolbar.height += ExtraHeight;
            panels.y += ExtraHeight;
            panels.height -= ExtraHeight;
            _position.SetValue(parts.GetValue(0), toolbar);
            _position.SetValue(parts.GetValue(1), panels);
        }
    }
}
#endif
