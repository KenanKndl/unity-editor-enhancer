using System;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace LenzDev.EditorCustomizer
{
    /// <summary>
    /// Dresses Unity's own Transform Inspector. The built-in inspector draws every control and owns
    /// every behavior (rotation handling, constrained scale, prefab overrides, undo, context menus,
    /// drag-to-edit labels); this editor only paints underneath it (row hover) and on top of it
    /// afterwards (axis chips, quieted defaults).
    ///
    /// Color carries information: an axis is drawn in its gizmo color only when its value differs
    /// from the default (0 for Position/Rotation, 1 for Scale), so a glance tells which axes were
    /// actually moved, turned or scaled.
    ///
    /// If the built-in inspector can't be found (a future Unity renames it), the editor steps aside
    /// and draws a plain Transform instead of guessing.
    /// </summary>
    [CustomEditor(typeof(Transform))]
    [CanEditMultipleObjects]
    internal sealed class TransformInspectorSkin : Editor
    {
        // Mirrors of Unity's internal layout constants (EditorGUI.kPrefixPaddingRight / kSpacingSubLabel),
        // and the extra width the Scale row adds to its X/Y/Z labels (LinkedVector3Field's kPrefixWidthOffset).
        private const float PrefixPaddingRight = 2f;
        private const float SpacingSubLabel = 4f;
        private const float ScaleLabelOffset = 3.65f;
        private const int Rows = 3;
        private const int Axes = 3;
        private const int ScaleRow = 2;

        private const float ChipTintAlpha = 0.16f;
        private const float DefaultValueVeilAlpha = 0.45f;

        private static readonly Type BuiltInInspectorType =
            typeof(Editor).Assembly.GetType("UnityEditor.TransformInspector");

        private static readonly Type InspectorWindowType =
            typeof(Editor).Assembly.GetType("UnityEditor.InspectorWindow");

        // Rotation is shown as Unity's stored euler hint (what the fields display), not localEulerAngles,
        // which can disagree for the same rotation. Fall back to localEulerAngles if the API moves.
        private static readonly MethodInfo GetLocalEulerAnglesMethod = typeof(Transform).GetMethod(
            "GetLocalEulerAngles", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly PropertyInfo RotationOrderProperty = typeof(Transform).GetProperty(
            "rotationOrder", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static readonly GUIContent[] AxisLabels =
        {
            new GUIContent("X"), new GUIContent("Y"), new GUIContent("Z")
        };

        private static readonly GUIContent WidestAxisLabel = new GUIContent("W");
        private static readonly string[] RowProperties = { "m_LocalPosition", "m_LocalRotation", "m_LocalScale" };
        private static readonly string[] RowLabels = { "Position", "Rotation", "Scale" };
        private static readonly string[] AxisNames = { "x", "y", "z" };

        private struct RowLayout
        {
            public Rect Row;
            public float FieldsX;
            public float CellWidth;
            public float SubLabelWidth0, SubLabelWidth1, SubLabelWidth2;

            public float SubLabelWidth(int axis) =>
                axis == 0 ? SubLabelWidth0 : axis == 1 ? SubLabelWidth1 : SubLabelWidth2;

            public Rect Cell(int axis) =>
                new Rect(FieldsX + axis * (CellWidth + SpacingSubLabel), Row.y, CellWidth, Row.height);

            public Rect Chip(int axis)
            {
                Rect cell = Cell(axis);
                // Runs from the cell's left edge one pixel into the value box, so the chip's right
                // border replaces the box's left border and the two read as one control.
                return new Rect(cell.x, cell.y, SubLabelWidth(axis) + PrefixPaddingRight + 1f, cell.height);
            }

            public Rect Box(int axis)
            {
                Rect cell = Cell(axis);
                float x = cell.x + SubLabelWidth(axis) + PrefixPaddingRight;
                return new Rect(x, cell.y, cell.xMax - x, cell.height);
            }
        }

        private readonly RowLayout[] _rows = new RowLayout[Rows];
        private readonly bool[,] _changed = new bool[Rows, Axes];

        private Editor _builtIn;
        private int _hoverRow = -1;
        private GUIStyle _chipLetter;
        private GUIStyle _chipLetterBold;
        private GUIStyle _rowLabel;
        private GUIStyle _rowLabelBold;

        private void OnEnable()
        {
            if (BuiltInInspectorType != null)
                _builtIn = CreateEditor(targets, BuiltInInspectorType);

            // The Inspector doesn't send mouse-move events by default; the row hover needs them.
            if (InspectorWindowType != null)
            {
                foreach (UnityEngine.Object window in Resources.FindObjectsOfTypeAll(InspectorWindowType))
                    ((EditorWindow)window).wantsMouseMove = true;
            }
        }

        private void OnDisable()
        {
            if (_builtIn != null)
                DestroyImmediate(_builtIn);
        }

        public override void OnInspectorGUI()
        {
            if (_builtIn == null)
            {
                DrawFallback();
                return;
            }

            // The built-in inspector forces wide mode and picks its own label width when the
            // Inspector is narrow, then resets the label width when it's done - capture it first.
            float labelWidth = EditorGUIUtility.wideMode
                ? EditorGUIUtility.labelWidth
                : EditorGUIUtility.currentViewWidth - 212f;

            // Zero-size, zero-margin marker: takes no space and doesn't move the rows below it.
            // Its rect is valid in every event but Layout.
            Rect anchor = GUILayoutUtility.GetRect(0f, 0f, GUILayout.ExpandWidth(true));
            Event e = Event.current;
            bool hasRects = e.type != EventType.Layout;

            if (hasRects)
                ComputeLayout(anchor, labelWidth);

            if (e.type == EventType.MouseMove || e.type == EventType.MouseLeaveWindow)
                TrackHover(e);

            if (e.type == EventType.Repaint)
                DrawRowHover();

            _builtIn.OnInspectorGUI();

            if (e.type == EventType.Repaint)
            {
                ReadChangedAxes();
                DrawRowLabels();
                DrawChipsAndDefaults();
            }
        }

        // ---------------------------------------------------------------- Layout

        private void ComputeLayout(Rect anchor, float labelWidth)
        {
            float line = EditorGUIUtility.singleLineHeight;
            float pitch = line + EditorGUIUtility.standardVerticalSpacing;
            float positionRotationLabelWidth = EditorStyles.label.CalcSize(WidestAxisLabel).x;

            // Horizontally the rows' margins collapse into the Inspector's own padding, so they line
            // up with the anchor; vertically each row still sits one top margin below it.
            Rect row = new Rect(anchor.x, anchor.y + EditorStyles.layerMaskField.margin.top, anchor.width, line);

            for (int r = 0; r < Rows; r++, row.y += pitch)
            {
                float fieldsX = row.x + labelWidth + PrefixPaddingRight;
                float cellWidth = (row.xMax - fieldsX - (Axes - 1) * SpacingSubLabel) / Axes;

                float W(int axis)
                {
                    float x = EditorStyles.label.CalcSize(AxisLabels[axis]).x;
                    return r == ScaleRow ? x + ScaleLabelOffset : Mathf.Max(x, positionRotationLabelWidth);
                }

                _rows[r] = new RowLayout
                {
                    Row = row,
                    FieldsX = fieldsX,
                    CellWidth = cellWidth,
                    SubLabelWidth0 = W(0),
                    SubLabelWidth1 = W(1),
                    SubLabelWidth2 = W(2),
                };
            }
        }

        // ---------------------------------------------------------------- Hover

        private void TrackHover(Event e)
        {
            int hovered = -1;
            if (e.type == EventType.MouseMove)
            {
                for (int r = 0; r < Rows; r++)
                {
                    if (HoverRect(r).Contains(e.mousePosition))
                    {
                        hovered = r;
                        break;
                    }
                }
            }

            if (hovered != _hoverRow)
            {
                _hoverRow = hovered;
                Repaint();
            }
        }

        // The full row plus the gaps around it, so the highlight reads as a band rather than a box.
        private Rect HoverRect(int r)
        {
            Rect row = _rows[r].Row;
            float spacing = EditorGUIUtility.standardVerticalSpacing;
            return new Rect(row.x - 4f, row.y - spacing * 0.5f, row.width + 6f, row.height + spacing);
        }

        private void DrawRowHover()
        {
            if (_hoverRow < 0)
                return;

            Color band = EditorGUIUtility.isProSkin ? new Color(1f, 1f, 1f, 0.045f) : new Color(0f, 0f, 0f, 0.05f);
            EditorGUI.DrawRect(HoverRect(_hoverRow), band);
        }

        // ---------------------------------------------------------------- Changed axes

        private void ReadChangedAxes()
        {
            Array.Clear(_changed, 0, _changed.Length);
            foreach (UnityEngine.Object o in targets)
            {
                var t = o as Transform;
                if (t == null)
                    continue;

                Vector3 position = t.localPosition;
                Vector3 rotation = DisplayedEuler(t);
                Vector3 scale = t.localScale;

                for (int i = 0; i < Axes; i++)
                {
                    _changed[0, i] |= position[i] != 0f;
                    _changed[1, i] |= rotation[i] != 0f;
                    _changed[2, i] |= scale[i] != 1f;
                }
            }
        }

        private static Vector3 DisplayedEuler(Transform t)
        {
            if (GetLocalEulerAnglesMethod != null && RotationOrderProperty != null)
            {
                try
                {
                    return (Vector3)GetLocalEulerAnglesMethod.Invoke(t, new[] { RotationOrderProperty.GetValue(t) });
                }
                catch (Exception)
                {
                    // Fall through to the public API.
                }
            }

            return t.localEulerAngles;
        }

        private bool RowChanged(int r) => _changed[r, 0] || _changed[r, 1] || _changed[r, 2];

        // ---------------------------------------------------------------- Drawing

        // While a value is being typed, nothing is quieted: the field being edited must read clearly,
        // and IMGUI doesn't say which field that is.
        private static bool Editing => EditorGUIUtility.editingTextField;

        private void DrawRowLabels()
        {
            EnsureStyles();
            if (Editing || AnimationMode.InAnimationMode())
                return;

            for (int r = 0; r < Rows; r++)
            {
                if (RowChanged(r) || r == _hoverRow)
                    continue;

                // Quiet a row that is entirely at its defaults: redraw its label in the dim tone.
                var label = new GUIContent(L10n.Tr(RowLabels[r]));
                GUIStyle style = IsOverridden(RowProperties[r]) ? _rowLabelBold : _rowLabel;
                Rect row = _rows[r].Row;
                Rect rect = new Rect(row.x, row.y, style.CalcSize(label).x + 1f, row.height);
                rect.width = Mathf.Min(rect.width, _rows[r].FieldsX - row.x - 24f);

                EditorGUI.DrawRect(rect, InspectorBackground);
                style.Draw(rect, label, false, false, false, false);
            }
        }

        private void DrawChipsAndDefaults()
        {
            EnsureStyles();
            Vector2 mouse = Event.current.mousePosition;
            bool quiet = !Editing;
            Color inspectorBackground = InspectorBackground;

            for (int r = 0; r < Rows; r++)
            {
                RowLayout layout = _rows[r];
                for (int i = 0; i < Axes; i++)
                {
                    bool changed = _changed[r, i];
                    Rect chip = layout.Chip(i);
                    Rect box = layout.Box(i);
                    Rect cell = layout.Cell(i);

                    // Clear Unity's own letter, then draw the chip with the field's own style so its
                    // border, corners and hover state match the value box in either skin.
                    EditorGUI.DrawRect(new Rect(cell.x, cell.y, chip.width - 1f, cell.height), inspectorBackground);
                    EditorStyles.numberField.Draw(chip, GUIContent.none, box.Contains(mouse), false, false, false);

                    Rect inner = new Rect(chip.x + 1f, chip.y + 1f, chip.width - 2f, chip.height - 2f);
                    if (changed)
                    {
                        Color tint = AxisColor(i);
                        tint.a = GUI.enabled ? ChipTintAlpha : ChipTintAlpha * 0.5f;
                        EditorGUI.DrawRect(inner, tint);
                    }

                    GUIStyle letter = IsOverridden(RowProperties[r] + "." + AxisNames[i]) ? _chipLetterBold : _chipLetter;
                    letter.normal.textColor = changed ? AxisColor(i) : DimText;
                    letter.Draw(inner, AxisLabels[i], false, false, false, false);

                    // Quiet a value sitting at its default, unless it's being pointed at.
                    if (quiet && !changed && !box.Contains(mouse))
                    {
                        Color veil = FieldBackground;
                        veil.a = DefaultValueVeilAlpha;
                        EditorGUI.DrawRect(new Rect(box.x + 2f, box.y + 2f, box.width - 3f, box.height - 4f), veil);
                    }
                }
            }
        }

        private bool IsOverridden(string path)
        {
            SerializedProperty property = serializedObject.FindProperty(path);
            return property != null && property.prefabOverride && !property.isDefaultOverride;
        }

        private void EnsureStyles()
        {
            if (_chipLetter != null)
                return;

            _chipLetter = new GUIStyle(EditorStyles.label)
            {
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 0, 0),
            };
            _chipLetterBold = new GUIStyle(_chipLetter) { font = EditorStyles.boldLabel.font, fontStyle = FontStyle.Bold };

            _rowLabel = new GUIStyle(EditorStyles.label);
            _rowLabel.normal.textColor = DimText;
            _rowLabelBold = new GUIStyle(_rowLabel) { font = EditorStyles.boldLabel.font, fontStyle = FontStyle.Bold };
        }

        // ---------------------------------------------------------------- Palette

        // Unity's scene-gizmo axis hues, tuned per skin so the letters read at body-text contrast.
        private static Color AxisColor(int axis)
        {
            bool dark = EditorGUIUtility.isProSkin;
            switch (axis)
            {
                case 0: return dark ? new Color(0.95f, 0.42f, 0.36f) : new Color(0.75f, 0.18f, 0.12f);
                case 1: return dark ? new Color(0.58f, 0.86f, 0.36f) : new Color(0.25f, 0.55f, 0.10f);
                default: return dark ? new Color(0.42f, 0.64f, 1.00f) : new Color(0.15f, 0.38f, 0.85f);
            }
        }

        private static Color DimText =>
            EditorGUIUtility.isProSkin ? new Color32(128, 128, 128, 255) : new Color32(120, 120, 120, 255);

        private static Color InspectorBackground =>
            EditorGUIUtility.isProSkin ? new Color32(56, 56, 56, 255) : new Color32(200, 200, 200, 255);

        private static Color FieldBackground =>
            EditorGUIUtility.isProSkin ? new Color32(42, 42, 42, 255) : new Color32(240, 240, 240, 255);

        // ---------------------------------------------------------------- Fallback

        private void DrawFallback()
        {
            serializedObject.Update();
            EditorGUILayout.PropertyField(serializedObject.FindProperty("m_LocalPosition"), new GUIContent("Position"));

            var transform = (Transform)target;
            EditorGUI.BeginChangeCheck();
            Vector3 euler = EditorGUILayout.Vector3Field("Rotation", transform.localEulerAngles);
            if (EditorGUI.EndChangeCheck())
            {
                foreach (UnityEngine.Object t in targets)
                {
                    Undo.RecordObject(t, "Set Rotation");
                    ((Transform)t).localEulerAngles = euler;
                }
            }

            EditorGUILayout.PropertyField(serializedObject.FindProperty("m_LocalScale"), new GUIContent("Scale"));
            serializedObject.ApplyModifiedProperties();
        }
    }
}
