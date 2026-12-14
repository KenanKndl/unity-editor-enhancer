#if UNITY_EDITOR_WIN && UNITY_6000_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEditor;
using UnityEditor.Overlays;
using UnityEditor.Toolbars;
using UnityEngine;
using UnityEngine.UIElements;

namespace LenzDev.EditorCustomizer
{
    /// <summary>
    /// Windows draws the main window's menu strip (File, Edit, ...) itself and has no dark version
    /// of it. This detaches that strip from the main window and puts the same menus on Unity's own
    /// main toolbar instead. Each button opens Unity's real menu through
    /// EditorUtility.DisplayPopupMenu, so items, validation, shortcuts and package menus are all
    /// Unity's own; only where the menu opens from changes.
    /// The native menu is never destroyed: its handle is kept for the session and attached again
    /// when the option is turned off. No window procedure is hooked.
    /// </summary>
    [InitializeOnLoad]
    internal static class WindowsMenuInToolbar
    {
        private const string PrefKey = "LenzDev_MenuInToolbar";
        private const string MenuPath = "Tools/LenzDev/Editor Enhancer/Menus in Toolbar";
        private const string ToolbarPath = "Editor Enhancer/Menus";
        private const string SessionMenuKey = "LenzDev_MenuInToolbar_Menu";
        private const string SessionShownKey = "LenzDev_MenuInToolbar_Shown";
        private const double ScanIntervalSeconds = 0.5;

        private static readonly string[] FallbackRoots =
            { "File", "Edit", "Assets", "GameObject", "Component", "Services", "Tools", "Window", "Help" };

        private const float CompactHysteresis = 12f;

        private static double _nextScan;
        private static string[] _roots = Array.Empty<string>();

        // Narrow windows fold the menus into a single "Menu" button.
        private static bool _compact;
        private static float _fullMenusWidth;

        static WindowsMenuInToolbar()
        {
            EditorApplication.update += Tick;
            EditorApplication.delayCall += Sync;
        }

        /// <summary>On by default; applied as soon as it changes.</summary>
        internal static bool Enabled
        {
            get => EditorPrefs.GetBool(PrefKey, true);
            set
            {
                EditorPrefs.SetBool(PrefKey, value);
                SessionState.EraseBool(SessionShownKey);
                Sync();
            }
        }

        [MenuItem(MenuPath, priority = 101)]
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

        // ---------------------------------------------------------------- toolbar

        [MainToolbarElement(ToolbarPath, defaultDockPosition = MainToolbarDockPosition.Left, defaultDockIndex = -100)]
        private static IEnumerable<MainToolbarElement> CreateElements()
        {
            if (!Enabled)
                yield break;

            if (_compact)
            {
                var menu = new MainToolbarContent("Menu", null, string.Empty);
                yield return new MainToolbarDropdown(menu, OpenRootList) { displayed = true };
                yield break;
            }

            foreach (string root in _roots)
            {
                string path = root + "/";
                var content = new MainToolbarContent(root, null, string.Empty);
                yield return new MainToolbarDropdown(content, rect => Open(path, rect)) { displayed = true };
            }
        }

        private static void Open(string menuPath, Rect activator)
        {
            EditorUtility.DisplayPopupMenu(new Rect(activator.x, activator.yMax, 0f, 0f), menuPath, null);
        }

        // The folded menu: pick a top-level menu, then Unity's own menu opens in the same place.
        // Drawn as a small popup rather than a GenericMenu: on Windows a GenericMenu makes Unity
        // rebuild and re-attach the native menu strip while it is open.
        private static void OpenRootList(Rect activator)
        {
            UnityEditor.PopupWindow.Show(activator, new RootMenuList(_roots));
        }

        /// <summary>
        /// Folds the menus into one button when the full row wouldn't fit beside everything else on
        /// the toolbar, and unfolds them once there is room again (with a little slack, so a window
        /// resized right at the edge doesn't flicker between the two).
        /// </summary>
        private static void UpdateCompact()
        {
            if (!MainToolbarLayout.TryMeasure(ToolbarPath, out float toolbarWidth, out float othersWidth, out float ownWidth))
                return;

            if (!_compact && ownWidth > 0f)
                _fullMenusWidth = ownWidth;
            if (_fullMenusWidth <= 0f)
                return;

            float needed = othersWidth + _fullMenusWidth;
            bool compact = _compact ? toolbarWidth < needed + CompactHysteresis : toolbarWidth < needed;
            if (compact == _compact)
                return;

            _compact = compact;
            MainToolbar.Refresh(ToolbarPath);
            EditorApplication.delayCall += StyleButtons;
        }

        // Menu names read as a menu bar, not as a row of drop-downs: no arrows, tighter padding.
        private static void StyleButtons()
        {
            VisualElement root = UnityMainWindow.FindToolbarElement(ToolbarPath);
            root?.Query<EditorToolbarDropdown>().ForEach(button =>
            {
                VisualElement arrow = button.Q(className: "unity-icon-arrow");
                if (arrow == null || arrow.style.display == DisplayStyle.None)
                    return;

                arrow.style.display = DisplayStyle.None;
                button.style.paddingLeft = 6;
                button.style.paddingRight = 6;
                button.style.marginLeft = 0;
                button.style.marginRight = 0;
            });
        }

        /// <summary>The list behind the folded "Menu" button, styled like Unity's own menus.</summary>
        private sealed class RootMenuList : PopupWindowContent
        {
            private const float RowHeight = 22f;
            private const float Padding = 4f;
            private const float Width = 180f;

            private static readonly Color Background = new Color32(46, 46, 46, 255);
            private static readonly Color Border = new Color32(25, 25, 25, 255);
            private static readonly Color Highlight = new Color32(44, 93, 135, 255);

            private readonly string[] _roots;
            private GUIStyle _label;

            public RootMenuList(string[] roots)
            {
                _roots = roots;
            }

            public override Vector2 GetWindowSize() => new Vector2(Width, _roots.Length * RowHeight + Padding * 2);

            public override void OnOpen() => editorWindow.wantsMouseMove = true;

            public override void OnGUI(Rect rect)
            {
                _label ??= new GUIStyle(EditorStyles.label) { padding = new RectOffset(22, 8, 0, 0), alignment = TextAnchor.MiddleLeft };

                Event e = Event.current;
                if (e.type == EventType.Repaint)
                {
                    EditorGUI.DrawRect(rect, Border);
                    EditorGUI.DrawRect(new Rect(rect.x + 1, rect.y + 1, rect.width - 2, rect.height - 2), Background);
                }

                for (int i = 0; i < _roots.Length; i++)
                {
                    var row = new Rect(rect.x + 1, rect.y + Padding + i * RowHeight, rect.width - 2, RowHeight);
                    bool hover = row.Contains(e.mousePosition);

                    if (e.type == EventType.Repaint)
                    {
                        if (hover)
                            EditorGUI.DrawRect(row, Highlight);
                        _label.Draw(row, _roots[i], false, false, false, false);
                    }
                    else if (e.type == EventType.MouseDown && e.button == 0 && hover)
                    {
                        // Opened right here, inside the click, like a submenu flying out to the right
                        // of the row: Unity positions it from this view's own coordinates.
                        e.Use();
                        EditorUtility.DisplayPopupMenu(new Rect(row.xMax, row.y, 0f, 0f), _roots[i] + "/", null);
                        editorWindow.Close();
                        GUIUtility.ExitGUI();
                    }
                }

                if (e.type == EventType.MouseMove)
                    editorWindow.Repaint();
            }
        }

        // ---------------------------------------------------------------- native menu

        private static void Tick()
        {
            if (EditorApplication.timeSinceStartup < _nextScan)
                return;

            _nextScan = EditorApplication.timeSinceStartup + ScanIntervalSeconds;
            Sync();
        }

        // Unity can attach a rebuilt menu after a script reload, so this runs on a timer as well.
        private static void Sync()
        {
            IntPtr window = UnityMainWindow.Handle;
            if (window == IntPtr.Zero)
                return;

            IntPtr attached = GetMenu(window);

            if (Enabled)
            {
                if (attached != IntPtr.Zero)
                {
                    SessionState.SetString(SessionMenuKey, attached.ToInt64().ToString());
                    SetMenu(window, IntPtr.Zero);
                }
            }
            else if (attached == IntPtr.Zero)
            {
                IntPtr saved = StoredMenu();
                if (saved != IntPtr.Zero && IsMenu(saved))
                {
                    SetMenu(window, saved);
                    DrawMenuBar(window);
                }
            }

            string[] roots = Enabled ? ReadRoots(StoredMenu()) : Array.Empty<string>();
            if (!Same(roots, _roots))
            {
                _roots = roots;
                MainToolbar.Refresh(ToolbarPath);
                EditorApplication.delayCall += StyleButtons;
            }

            if (Enabled)
            {
                ShowOnToolbar();
                StyleButtons();
            }

            MainToolbarLayout.Apply(Enabled, ToolbarPath);

            if (Enabled)
            {
                MainToolbarLayout.TrackResize(Sync);
                UpdateCompact();
            }
        }

        // Unity adds new toolbar elements hidden. The menus replace the native strip, so they are
        // shown whenever the option is on; hiding them from the toolbar's own menu turns it off.
        private static void ShowOnToolbar()
        {
            if (!UnityMainWindow.TryGetToolbarOverlay(ToolbarPath, out Overlay overlay) || overlay.displayed)
                return;

            if (SessionState.GetBool(SessionShownKey, false))
            {
                // The user hid it from the toolbar this session: give the native strip back.
                Enabled = false; // applies itself
                return;
            }

            overlay.displayed = true;
            SessionState.SetBool(SessionShownKey, true);
        }

        private static IntPtr StoredMenu()
        {
            return long.TryParse(SessionState.GetString(SessionMenuKey, ""), out long value)
                ? new IntPtr(value)
                : IntPtr.Zero;
        }

        private static string[] ReadRoots(IntPtr menu)
        {
            if (menu == IntPtr.Zero || !IsMenu(menu))
                return FallbackRoots;

            int count = GetMenuItemCount(menu);
            var roots = new List<string>(count);
            var text = new StringBuilder(128);
            for (int i = 0; i < count; i++)
            {
                text.Clear();
                if (GetMenuStringW(menu, (uint)i, text, text.Capacity, MfByPosition) <= 0)
                    continue;

                string name = text.ToString().Replace("&", string.Empty).Trim();
                if (name.Length > 0)
                    roots.Add(name);
            }
            return roots.Count > 0 ? roots.ToArray() : FallbackRoots;
        }

        private static bool Same(string[] a, string[] b)
        {
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i])
                    return false;
            return true;
        }

        // ---------------------------------------------------------------- Win32

        private const uint MfByPosition = 0x0400;

        [DllImport("user32.dll")]
        private static extern IntPtr GetMenu(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool SetMenu(IntPtr hwnd, IntPtr menu);

        [DllImport("user32.dll")]
        private static extern bool DrawMenuBar(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsMenu(IntPtr menu);

        [DllImport("user32.dll")]
        private static extern int GetMenuItemCount(IntPtr menu);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetMenuStringW(IntPtr menu, uint item, StringBuilder text, int max, uint flags);
    }
}
#endif
