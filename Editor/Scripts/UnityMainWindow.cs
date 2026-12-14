#if UNITY_EDITOR_WIN && UNITY_6000_3_OR_NEWER
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEditor.Overlays;
using UnityEngine;
using UnityEngine.UIElements;

namespace LenzDev.EditorCustomizer
{
    /// <summary>
    /// Finds the Editor's main Windows window and the main toolbar's overlays, shared by the
    /// options that move window chrome onto the toolbar.
    /// At startup the main window is the only one of this process carrying a menu strip; its handle
    /// is then kept in SessionState, so it is still found once the strip has been detached.
    /// </summary>
    internal static class UnityMainWindow
    {
        private const string SessionWindowKey = "LenzDev_MainWindowHandle";

        private static readonly uint ProcessId = (uint)Process.GetCurrentProcess().Id;

        public static IntPtr Handle
        {
            get
            {
                if (long.TryParse(SessionState.GetString(SessionWindowKey, ""), out long saved))
                {
                    var cached = new IntPtr(saved);
                    if (IsWindow(cached) && OwnedByUs(cached))
                        return cached;
                }

                IntPtr found = IntPtr.Zero;
                EnumWindows((hwnd, _) =>
                {
                    if (OwnedByUs(hwnd) && IsWindowVisible(hwnd) && GetMenu(hwnd) != IntPtr.Zero)
                    {
                        found = hwnd;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);

                if (found != IntPtr.Zero)
                    SessionState.SetString(SessionWindowKey, found.ToInt64().ToString());
                return found;
            }
        }

        public static bool TryGetToolbarOverlay(string path, out Overlay overlay)
        {
            overlay = null;
            EditorWindow toolbar = Toolbar;
            return toolbar != null && toolbar.TryGetOverlay(path, out overlay);
        }

        /// <summary>
        /// The overlay's element on the toolbar. Unity names it after the element's path with
        /// spaces removed (MainToolbarElementAttribute.ussName).
        /// </summary>
        public static VisualElement FindToolbarElement(string path)
        {
            EditorWindow toolbar = Toolbar;
            return toolbar == null ? null : toolbar.rootVisualElement.Q(path.Replace(" ", string.Empty));
        }

        public static EditorWindow Toolbar
        {
            get
            {
                Type type = typeof(EditorWindow).Assembly.GetType("UnityEditor.MainToolbarWindow");
                if (type == null)
                    return null;

                UnityEngine.Object[] windows = Resources.FindObjectsOfTypeAll(type);
                return windows.Length > 0 ? windows[0] as EditorWindow : null;
            }
        }

        private static bool OwnedByUs(IntPtr hwnd)
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid == ProcessId;
        }

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetMenu(IntPtr hwnd);
    }
}
#endif
