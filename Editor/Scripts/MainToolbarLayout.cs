#if UNITY_EDITOR_WIN && UNITY_6000_3_OR_NEWER
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Overlays;
using UnityEngine;
using UnityEngine.UIElements;

namespace LenzDev.EditorCustomizer
{
    /// <summary>
    /// Keeps Play/Pause/Step centred on the window once the menus sit on the toolbar.
    /// - The overlays Unity puts on the left (account, Asset Store, AI, Version Control, ...) are
    ///   moved to the start of the right-hand group, so the left holds only the menus. Their
    ///   original places are remembered and restored when the menus go back to Windows' strip.
    /// - Unity centres the middle group in the space left between the two side groups, so a wide
    ///   left group pushes it right. The side groups are given equal widths instead, corrected for
    ///   whatever sits outside them (the product label on the left, the window buttons on the
    ///   right), which puts the middle group on the window's centre line.
    /// Uses the overlay container's internal docking API; if Unity changes it, nothing moves.
    /// </summary>
    internal static class MainToolbarLayout
    {
        private const string MovedPrefKey = "LenzDev_ToolbarMovedOverlays";
        private const string BeforeClass = "unity-overlay-container__before-spacer-container";
        private const string AfterClass = "unity-overlay-container__after-spacer-container";
        private const string MiddleClass = "unity-overlay-container__middle-container";
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        /// <summary>Applies or undoes the layout. Cheap enough to call on every sync.</summary>
        public static void Apply(bool active, string ownOverlayId)
        {
            if (active)
                MoveLeftGroupRight(ownOverlayId);
            else
                RestoreLeftGroup();

            BalanceSides(active);
        }

        // ---------------------------------------------------------------- moving overlays

        private static void MoveLeftGroupRight(string ownOverlayId)
        {
            if (EditorPrefs.HasKey(MovedPrefKey))
                return; // already moved; later rearrangements by the user are theirs to keep

            if (!TryGetDocking(out List<Overlay> overlays, out Func<Overlay, (Enum section, int index)?> locate,
                    out Action<Overlay, string, int> dock))
                return;

            var left = overlays
                .Where(o => o.id != ownOverlayId)
                .Select(o => (overlay: o, place: locate(o)))
                .Where(x => x.place.HasValue && x.place.Value.section.ToString() == "BeforeSpacer")
                .OrderBy(x => x.place.Value.index)
                .ToList();

            if (left.Count == 0)
                return;

            EditorPrefs.SetString(MovedPrefKey,
                string.Join("\n", left.Select(x => x.place.Value.index + "|" + x.overlay.id)));

            // The right-hand group counts its indices from the window's right edge, so the group
            // goes in after everything already there (further left), last one first, to keep
            // its left-to-right order.
            int alreadyRight = overlays.Count(o => locate(o)?.section.ToString() == "AfterSpacer");
            for (int i = 0; i < left.Count; i++)
                dock(left[left.Count - 1 - i].overlay, "AfterSpacer", alreadyRight + i);
        }

        private static void RestoreLeftGroup()
        {
            if (!EditorPrefs.HasKey(MovedPrefKey))
                return;

            string saved = EditorPrefs.GetString(MovedPrefKey, "");
            EditorPrefs.DeleteKey(MovedPrefKey);

            if (!TryGetDocking(out List<Overlay> overlays, out _, out Action<Overlay, string, int> dock))
                return;

            foreach (string line in saved.Split('\n').OrderBy(l => l.Length > 0 && int.TryParse(l.Split('|')[0], out int n) ? n : 0))
            {
                int bar = line.IndexOf('|');
                if (bar < 0 || !int.TryParse(line.Substring(0, bar), out int index))
                    continue;

                string id = line.Substring(bar + 1);
                Overlay overlay = overlays.FirstOrDefault(o => o.id == id);
                if (overlay != null)
                    dock(overlay, "BeforeSpacer", index);
            }
        }

        private static bool TryGetDocking(out List<Overlay> overlays,
            out Func<Overlay, (Enum section, int index)?> locate, out Action<Overlay, string, int> dock)
        {
            overlays = null;
            locate = null;
            dock = null;

            EditorWindow toolbar = UnityMainWindow.Toolbar;
            object canvas = toolbar?.GetType().GetProperty("overlayCanvas", Any)?.GetValue(toolbar);
            if (!(canvas?.GetType().GetProperty("overlays", Any)?.GetValue(canvas) is IEnumerable all))
                return false;

            overlays = all.Cast<Overlay>().ToList();
            if (overlays.Count == 0)
                return false;

            PropertyInfo containerProperty = typeof(Overlay).GetProperty("container", Any);
            Type sectionType = typeof(Overlay).Assembly.GetType("UnityEditor.Overlays.OverlayContainerSection");
            MethodInfo dockAt = typeof(Overlay).GetMethods(Any).FirstOrDefault(m =>
            {
                ParameterInfo[] p = m.GetParameters();
                return m.Name == "DockAt" && p.Length == 4 && p[1].ParameterType == sectionType && p[2].ParameterType == typeof(int);
            });

            object container = containerProperty?.GetValue(overlays.First(o => containerProperty.GetValue(o) != null));
            MethodInfo getIndex = container?.GetType().GetMethods(Any).FirstOrDefault(m =>
            {
                ParameterInfo[] p = m.GetParameters();
                return m.Name == "GetOverlayIndex" && p.Length == 3 && p[1].ParameterType.GetElementType() == sectionType;
            });

            if (sectionType == null || dockAt == null || container == null || getIndex == null)
                return false;

            object hint = Activator.CreateInstance(dockAt.GetParameters()[3].ParameterType);

            locate = overlay =>
            {
                object[] args = { overlay, null, 0 };
                if (containerProperty.GetValue(overlay) != container || !(bool)getIndex.Invoke(container, args))
                    return null;
                return ((Enum)args[1], (int)args[2]);
            };

            dock = (overlay, section, index) =>
                dockAt.Invoke(overlay, new[] { container, Enum.Parse(sectionType, section), index, hint });

            return true;
        }

        // ---------------------------------------------------------------- centring

        private static void BalanceSides(bool active)
        {
            EditorWindow toolbar = UnityMainWindow.Toolbar;
            VisualElement root = toolbar != null ? toolbar.rootVisualElement : null;
            VisualElement before = root?.Q(className: BeforeClass);
            VisualElement after = root?.Q(className: AfterClass);
            if (before == null || after == null)
                return;

            VisualElement container = before.parent;
            while (container != null && container.parent != root)
                container = container.parent;

            if (!active)
            {
                Reset(before);
                Reset(after);
                if (container != null && container.style.overflow.keyword != StyleKeyword.Null)
                    container.style.overflow = StyleKeyword.Null;
                return;
            }

            if (container == null || float.IsNaN(container.layout.width))
                return;

            // Last resort for a window too narrow for even the folded menus: the groups are cut off
            // at the container's edge instead of drawing over the window buttons.
            if (container.style.overflow.value != Overflow.Hidden)
                container.style.overflow = Overflow.Hidden;

            // Whatever sits outside the container on either side shifts its centre off the window's.
            float outsideLeft = container.worldBound.xMin - root.worldBound.xMin;
            float outsideRight = root.worldBound.xMax - container.worldBound.xMax;
            float skew = Mathf.Round(outsideRight - outsideLeft);
            float skewLeft = Mathf.Max(0f, skew);
            float skewRight = Mathf.Max(0f, -skew);

            // Centring only works while each side's content fits its half. When the window is too
            // narrow for that, the sides are packed against their edges instead, and never narrower
            // than their content: if even that doesn't fit, the toolbar's scroll view clips the
            // right end rather than letting groups draw over each other. Content widths don't depend
            // on which layout is active, so this can't flip back and forth.
            VisualElement middle = root.Q(className: MiddleClass);
            float available = container.layout.width - (middle != null ? middle.layout.width : 0f);
            float share = (available - skewLeft - skewRight) / 2f;
            if (ContentWidth(before) > skewLeft + share || ContentWidth(after) > skewRight + share)
            {
                Pack(before);
                Pack(after);
                return;
            }

            Set(before, skewLeft, Justify.FlexStart);
            Set(after, skewRight, Justify.FlexEnd);
        }

        /// <summary>
        /// The toolbar's width, and the width everything on it needs except the given overlay:
        /// what sits outside the overlay container, the middle group and both side groups.
        /// </summary>
        public static bool TryMeasure(string excludedOverlayId, out float toolbarWidth, out float othersWidth,
            out float excludedWidth)
        {
            toolbarWidth = othersWidth = excludedWidth = 0f;
            EditorWindow toolbar = UnityMainWindow.Toolbar;
            VisualElement root = toolbar != null ? toolbar.rootVisualElement : null;
            VisualElement before = root?.Q(className: BeforeClass);
            VisualElement after = root?.Q(className: AfterClass);
            VisualElement middle = root?.Q(className: MiddleClass);
            VisualElement excluded = UnityMainWindow.FindToolbarElement(excludedOverlayId);
            if (before == null || after == null || middle == null || float.IsNaN(root.layout.width))
                return false;

            VisualElement container = before.parent;
            while (container != null && container.parent != root)
                container = container.parent;
            if (container == null)
                return false;

            excludedWidth = excluded != null && !float.IsNaN(excluded.layout.width) ? excluded.layout.width : 0f;
            toolbarWidth = root.layout.width;
            othersWidth = root.layout.width - container.layout.width   // outside the container
                + middle.layout.width + ContentWidth(before) + ContentWidth(after) - excludedWidth;
            return true;
        }

        /// <summary>Runs the callback whenever the toolbar changes size, so layout follows a resize at once.</summary>
        public static void TrackResize(Action onResize)
        {
            EditorWindow toolbar = UnityMainWindow.Toolbar;
            VisualElement root = toolbar != null ? toolbar.rootVisualElement : null;
            if (root == null || root == _trackedRoot)
                return;

            _trackedRoot?.UnregisterCallback<GeometryChangedEvent>(_resizeHandler);
            _resizeHandler = evt =>
            {
                if (!Mathf.Approximately(evt.oldRect.width, evt.newRect.width))
                    onResize();
            };
            root.RegisterCallback(_resizeHandler);
            _trackedRoot = root;
        }

        private static VisualElement _trackedRoot;
        private static EventCallback<GeometryChangedEvent> _resizeHandler;

        // The width the section's overlays need side by side, independent of the section's own size.
        // The overlays sit one level down, in the section's content element; that element is only
        // as wide as the section, so it can't be measured itself.
        private static float ContentWidth(VisualElement section)
        {
            VisualElement content = section.Q(className: "unity-overlay-container__content") ?? section;
            float width = 0f;
            foreach (VisualElement child in content.hierarchy.Children())
            {
                if (child.resolvedStyle.display == DisplayStyle.None || float.IsNaN(child.layout.width))
                    continue;
                width += child.layout.width + child.resolvedStyle.marginLeft + child.resolvedStyle.marginRight;
            }
            return width;
        }

        // Equal grow from a fixed basis: the two sides end up the same width (plus the skew),
        // unless their content needs more, in which case Unity's own layout takes over.
        // Each side's content stays against its outer edge, as Unity lays it out.
        private static void Set(VisualElement section, float basis, Justify justify)
        {
            if (section.style.flexBasis.value.value == basis && section.style.flexGrow.value == 1f
                && section.style.flexShrink.value == 0f && section.style.justifyContent.value == justify)
                return;

            section.style.flexBasis = basis;
            section.style.flexGrow = 1f;
            section.style.flexShrink = 0f;
            section.style.justifyContent = justify;
        }

        // Unity's own sizing, except a side may not shrink below its content.
        private static void Pack(VisualElement section)
        {
            if (section.style.flexBasis.keyword == StyleKeyword.Null && section.style.flexGrow.keyword == StyleKeyword.Null
                && section.style.flexShrink.value == 0f && section.style.justifyContent.keyword == StyleKeyword.Null)
                return;

            section.style.flexBasis = StyleKeyword.Null;
            section.style.flexGrow = StyleKeyword.Null;
            section.style.flexShrink = 0f;
            section.style.justifyContent = StyleKeyword.Null;
        }

        private static void Reset(VisualElement section)
        {
            if (section.style.flexBasis.keyword == StyleKeyword.Null && section.style.flexGrow.keyword == StyleKeyword.Null
                && section.style.flexShrink.keyword == StyleKeyword.Null && section.style.justifyContent.keyword == StyleKeyword.Null)
                return;

            section.style.flexBasis = StyleKeyword.Null;
            section.style.flexGrow = StyleKeyword.Null;
            section.style.flexShrink = StyleKeyword.Null;
            section.style.justifyContent = StyleKeyword.Null;
        }
    }
}
#endif
