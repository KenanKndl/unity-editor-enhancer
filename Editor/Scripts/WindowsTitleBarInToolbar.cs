#if UNITY_EDITOR_WIN && UNITY_6000_3_OR_NEWER
using System;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace LenzDev.EditorCustomizer
{
    /// <summary>
    /// Removes the Windows title bar from the Editor's main window and puts minimize, maximize and
    /// close at the right end of Unity's main toolbar, so the toolbar becomes the window's only
    /// top bar.
    /// - The window keeps its caption style, so Windows still treats it as a normal captioned
    ///   window: minimize/maximize/restore animations, the taskbar staying uncovered when
    ///   maximized. Only the caption's area is given to the client, by answering WM_NCCALCSIZE
    ///   in the window procedure.
    /// - An unmarked band along the top of the toolbar is a handle: dragging it (or any empty part of the toolbar)
    ///   posts Windows its own "title bar pressed" message, so moving, Aero Snap and dragging
    ///   between monitors are Windows' own behaviour. Double-clicking maximizes or restores; the
    ///   band's top edge resizes the window.
    /// - The three buttons send the window the same system commands its title bar would.
    /// The window procedure is restored before every script reload and when the editor quits, so
    /// Windows never calls into unloaded code. During the reload the caption style is cleared
    /// instead, so the title bar doesn't flash back.
    /// What this can't do: Windows 11's snap-layout flyout on the maximize button.
    /// </summary>
    [InitializeOnLoad]
    internal static class WindowsTitleBarInToolbar
    {
        private const string PrefKey = "LenzDev_TitleBarInToolbar";
        private const string MenuPath = "Tools/LenzDev/Editor Enhancer/Window Buttons in Toolbar";
        private const string ButtonsName = "LenzDevWindowButtons";
        private const string ButtonClass = "lenzdev-window-button";
        private const double ScanIntervalSeconds = 0.5;

        // Compact buttons: the whole cell takes the click (up to the window's top edge), only the
        // smaller rounded shape inside it is painted.
        private const float ButtonWidth = 30f;
        private const float ButtonsRightMargin = 4f;
        private const float ButtonsWidth = ButtonWidth * 3 + ButtonsRightMargin;
        private const float ShapeWidth = 26f;
        private const float ShapeHeight = 22f;
        private const float ShapeRadius = 5f;
        private const float ShapeAreaTop = 6f; // centres the shapes on the toolbar's other items
        private const float GlyphSize = 10f;
        private const double FadeInSeconds = 0.12;
        private const double FadeOutSeconds = 0.2;

        // The handle band along the top of the toolbar, and the part at its top edge that resizes the window.
        private const float StripHeight = 7f;
        private const float ResizeBand = 3f;
        private const float GroupsLift = 4f; // leaves the same room above and below the items
        private const string OverlayContainerName = "overlay-toolbar__top";

        private static readonly Color Hover = new Color(1f, 1f, 1f, 0.10f);
        private static readonly Color Pressed = new Color(1f, 1f, 1f, 0.06f);
        private static readonly Color CloseHover = new Color32(196, 43, 28, 255);
        private static readonly Color ClosePressed = new Color32(163, 38, 26, 255);
        private static readonly Color GlyphIdle = new Color(0.76f, 0.76f, 0.76f, 1f);
        private static readonly Color GlyphActive = Color.white;

        private static double _nextScan;
        private static VisualElement _root;
        private static VisualElement _buttons;
        private static VisualElement _strip;
        private static CaptionButton _maximizeButton;
        private static bool _maximized;
        private static IntPtr _releaseTarget;

        // Window procedure hook. The delegate is kept in a static field: Windows holds only a
        // pointer to it, and a collected delegate would crash the editor on the next message.
        private static readonly WndProc Procedure = OnWindowMessage;
        private static readonly IntPtr ProcedurePointer = Marshal.GetFunctionPointerForDelegate(Procedure);
        private static IntPtr _hookedWindow;
        private static IntPtr _originalProcedure;

        // Where Windows last put the window on leaving the maximized or minimized state, and until when.
        private static int _restoredX, _restoredY, _restoredWidth, _restoredHeight;
        private static int _restoredUntil;

        static WindowsTitleBarInToolbar()
        {
            EditorApplication.update += Tick;
            EditorApplication.delayCall += Sync;
            AssemblyReloadEvents.beforeAssemblyReload += () => { Detach(); Unhook(keepFrameless: true); };
            EditorApplication.quitting += () => Unhook(keepFrameless: true);
        }

        /// <summary>Off by default: it changes how the window itself behaves. Applied as soon as it changes.</summary>
        internal static bool Enabled
        {
            get => EditorPrefs.GetBool(PrefKey, false);
            set
            {
                EditorPrefs.SetBool(PrefKey, value);
                Sync();
            }
        }

        [MenuItem(MenuPath, priority = 102)]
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

        // ---------------------------------------------------------------- sync

        private static void Tick()
        {
            ReleaseAfterMove();
            UpdateMaximizeGlyph();

            if (EditorApplication.timeSinceStartup < _nextScan)
                return;

            _nextScan = EditorApplication.timeSinceStartup + ScanIntervalSeconds;
            Sync();
        }

        // Unity can reset the window style (layout changes, fullscreen toggles) or rebuild the
        // toolbar, so this re-checks on a timer and only touches what differs from what is wanted.
        private static void Sync()
        {
            IntPtr window = UnityMainWindow.Handle;
            if (window == IntPtr.Zero)
                return;

            if (!Enabled)
            {
                Detach();
                Unhook(keepFrameless: false);
                SetCaption(window, true);
                return;
            }

            // Hook first, then make sure the caption style is there: the frame is recalculated
            // through the hook, so the title bar never shows.
            if (!Hook(window))
            {
                Detach();
                return;
            }
            SetCaption(window, true);

            EditorWindow toolbar = UnityMainWindow.Toolbar;
            VisualElement root = toolbar != null ? toolbar.rootVisualElement : null;
            if (root != _root || _buttons == null || _buttons.parent != root)
                Attach(root);
        }

        private static void UpdateMaximizeGlyph()
        {
            if (_maximizeButton == null || _hookedWindow == IntPtr.Zero)
                return;

            bool maximized = IsZoomed(_hookedWindow);
            if (maximized == _maximized)
                return;

            _maximized = maximized;
            _maximizeButton.SetGlyph(maximized ? Icons.Restore : Icons.Maximize);
            _maximizeButton.tooltip = maximized ? "Restore Down" : "Maximize";
            RepaintToolbar();
        }

        private static void SetCaption(IntPtr window, bool caption)
        {
            long style = GetWindowLongPtr(window, GwlStyle).ToInt64();
            if (((style & WsCaption) == WsCaption) == caption)
                return;

            style = caption ? style | WsCaption : style & ~WsCaption;
            SetWindowLongPtr(window, GwlStyle, new IntPtr(style));
            FrameChanged(window);
        }

        private static void FrameChanged(IntPtr window)
        {
            SetWindowPos(window, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }

        // ---------------------------------------------------------------- window procedure

        private static bool Hook(IntPtr window)
        {
            // Already hooked. If another tool has since subclassed the window on top of us, it
            // still calls on into our procedure, so there is nothing to redo.
            if (_hookedWindow == window)
                return true;

            if (_hookedWindow != IntPtr.Zero)
                Unhook(keepFrameless: false);

            _originalProcedure = GetWindowLongPtr(window, GwlWndProc);
            if (_originalProcedure == IntPtr.Zero)
                return false;

            _hookedWindow = window;
            SetWindowLongPtr(window, GwlWndProc, ProcedurePointer);
            FrameChanged(window);
            return true;
        }

        private static void Unhook(bool keepFrameless)
        {
            IntPtr window = _hookedWindow;
            if (window == IntPtr.Zero)
                return;

            // Without the caption style the window looks the same with or without the hook.
            if (keepFrameless)
                SetCaption(window, false);

            if (GetWindowLongPtr(window, GwlWndProc) == ProcedurePointer)
                SetWindowLongPtr(window, GwlWndProc, _originalProcedure);
            else
                Debug.LogWarning("[Editor Enhancer] Another tool replaced the main window's procedure; " +
                    "restart the editor after turning off Window Buttons in Toolbar.");

            _hookedWindow = IntPtr.Zero;
            FrameChanged(window);
        }

        /// <summary>
        /// Everything goes to Unity's own procedure. Only the frame calculation is adjusted
        /// afterwards: the client area's top edge goes back up to the window's top edge, taking
        /// the caption's place. A maximized window hangs its frame over the monitor's edges, so
        /// there the top stays inset by that frame, as the sides already are.
        /// </summary>
        private static IntPtr OnWindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            IntPtr original = _originalProcedure;

            if (message == WmNcCalcSize && wParam != IntPtr.Zero && hwnd == _hookedWindow)
            {
                int top = Marshal.ReadInt32(lParam, 4); // NCCALCSIZE_PARAMS.rgrc[0].top
                IntPtr result = CallWindowProc(original, hwnd, message, wParam, lParam);
                try
                {
                    if (IsZoomed(hwnd))
                    {
                        uint dpi = GetDpiForWindow(hwnd);
                        top += GetSystemMetricsForDpi(SmCyFrame, dpi) + GetSystemMetricsForDpi(SmCxPaddedBorder, dpi);
                    }
                    Marshal.WriteInt32(lParam, 4, top);
                }
                catch
                {
                    // Leave Unity's own frame in place rather than let an exception reach Windows.
                }
                return result;
            }

            if (message == WmWindowPosChanging && hwnd == _hookedWindow)
                KeepRestoredPlacement(hwnd, lParam);

            if (message == WmNcDestroy && hwnd == _hookedWindow)
            {
                SetWindowLongPtr(hwnd, GwlWndProc, original);
                _hookedWindow = IntPtr.Zero;
            }

            return CallWindowProc(original, hwnd, message, wParam, lParam);
        }

        private static void Attach(VisualElement root)
        {
            Detach();
            if (root == null)
                return;

            _root = root;
            _root.RegisterCallback<PointerDownEvent>(OnToolbarPointerDown);

            // The handle band: empty room above the toolbar's own content.
            _root.style.paddingTop = StripHeight;
            _strip = new VisualElement { name = ButtonsName + "Strip", pickingMode = PickingMode.Position };
            _strip.style.position = Position.Absolute;
            _strip.style.left = 0;
            _strip.style.top = 0;
            _strip.style.right = ButtonsWidth;
            _strip.style.height = StripHeight;
            var resizeEdge = new VisualElement { pickingMode = PickingMode.Position };
            resizeEdge.style.position = Position.Absolute;
            resizeEdge.style.left = 0;
            resizeEdge.style.right = 0;
            resizeEdge.style.top = 0;
            resizeEdge.style.height = ResizeBand;
            SetCursor(resizeEdge, MouseCursor.ResizeVertical);
            _strip.Add(resizeEdge);
            _root.Insert(0, _strip);

            // Unity's toolbar groups keep their full height, so below the strip they'd sit low.
            // Shifted up by half the strip, they are centred in the space that's left.
            VisualElement groups = _root.Q(OverlayContainerName);
            if (groups != null)
                groups.style.translate = new Translate(0, -GroupsLift);

            _buttons = new VisualElement { name = ButtonsName };
            _buttons.style.flexDirection = FlexDirection.Row;
            _buttons.style.flexShrink = 0;
            _buttons.style.alignSelf = Align.Stretch;
            _buttons.style.marginLeft = 4;
            _buttons.style.paddingRight = ButtonsRightMargin;
            _buttons.style.marginTop = -StripHeight; // the click cells reach the window's top edge

            _maximizeButton = new CaptionButton(Icons.Maximize, "Maximize", Hover, Pressed, ToggleMaximized);
            _buttons.Add(new CaptionButton(Icons.Minimize, "Minimize", Hover, Pressed, () => SystemCommand(ScMinimize)));
            _buttons.Add(_maximizeButton);
            _buttons.Add(new CaptionButton(Icons.Close, "Close", CloseHover, ClosePressed, () => SystemCommand(ScClose)));

            // Last child of the toolbar row: after the "more" button, at the window's right edge.
            _root.Add(_buttons);
            _maximized = false; // the glyph starts as Maximize; Sync swaps it if the window is maximized
        }

        private static void Detach()
        {
            if (_root != null)
            {
                _root.UnregisterCallback<PointerDownEvent>(OnToolbarPointerDown);
                _root.style.paddingTop = StyleKeyword.Null;
                VisualElement groups = _root.Q(OverlayContainerName);
                if (groups != null)
                    groups.style.translate = StyleKeyword.Null;
            }
            _strip?.RemoveFromHierarchy();
            _buttons?.RemoveFromHierarchy();
            _root = null;
            _strip = null;
            _buttons = null;
            _maximizeButton = null;
        }

        // UI Toolkit only takes built-in cursors through an internal field.
        private static void SetCursor(VisualElement element, MouseCursor cursor)
        {
            try
            {
                object value = new UnityEngine.UIElements.Cursor();
                System.Reflection.PropertyInfo id = typeof(UnityEngine.UIElements.Cursor).GetProperty("defaultCursorId",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (id == null)
                    return;
                id.SetValue(value, (int)cursor);
                element.style.cursor = (UnityEngine.UIElements.Cursor)value;
            }
            catch
            {
                // Just the default arrow, then.
            }
        }

        private static void RepaintToolbar()
        {
            _root?.MarkDirtyRepaint();
            UnityMainWindow.Toolbar?.Repaint();
        }

        /// <summary>
        /// Leaving the maximized (or minimized) state, Windows puts the window back where it was.
        /// Unity then moves it once more, to make room above its client area for the title bar and
        /// menu it believes are still there: the same left, right and bottom edges, the top edge
        /// higher. That follow-up move is undone, so the window comes back exactly where it was.
        /// Only right after such a state change, so the user's own resizing is never touched.
        /// </summary>
        private static void KeepRestoredPlacement(IntPtr hwnd, IntPtr windowPos)
        {
            try
            {
                int x = Marshal.ReadInt32(windowPos, WindowPosX);
                int y = Marshal.ReadInt32(windowPos, WindowPosX + 4);
                int width = Marshal.ReadInt32(windowPos, WindowPosX + 8);
                int height = Marshal.ReadInt32(windowPos, WindowPosX + 12);
                uint flags = (uint)Marshal.ReadInt32(windowPos, WindowPosX + 16);

                if ((flags & SwpStateChanged) != 0)
                {
                    if (!IsZoomed(hwnd) && !IsIconic(hwnd) && (flags & (SwpNoMove | SwpNoSize)) == 0)
                    {
                        _restoredX = x;
                        _restoredY = y;
                        _restoredWidth = width;
                        _restoredHeight = height;
                        _restoredUntil = Environment.TickCount + 500;
                    }
                    return;
                }

                if (_restoredUntil == 0 || Environment.TickCount - _restoredUntil > 0
                    || (flags & (SwpNoMove | SwpNoSize)) != 0 || IsZoomed(hwnd))
                    return;

                bool sameSidesAndBottom = x == _restoredX && width == _restoredWidth
                    && y + height == _restoredY + _restoredHeight;
                if (!sameSidesAndBottom || y >= _restoredY)
                    return;

                Marshal.WriteInt32(windowPos, WindowPosX + 4, _restoredY);
                Marshal.WriteInt32(windowPos, WindowPosX + 12, _restoredHeight);
            }
            catch
            {
                // Leave the move as Unity asked for it.
            }
        }

        // ---------------------------------------------------------------- buttons

        /// <summary>A window button whose background and glyph colours fade between states.</summary>
        private sealed class CaptionButton : VisualElement
        {
            private readonly VisualElement _shape;
            private readonly Image _glyph;
            private readonly Color _hover;

            private Color _fromBack, _toBack, _fromInk, _toInk;
            private double _start, _duration;
            private bool _animating, _inside;

            public CaptionButton(Texture2D glyph, string tip, Color hover, Color pressed, Action action)
            {
                _hover = hover;
                tooltip = tip;
                AddToClassList(ButtonClass);
                style.width = ButtonWidth;
                style.paddingTop = ShapeAreaTop;
                style.alignItems = Align.Center;
                style.justifyContent = Justify.Center;

                _shape = new VisualElement { pickingMode = PickingMode.Ignore };
                _shape.style.width = ShapeWidth;
                _shape.style.height = ShapeHeight;
                _shape.style.alignItems = Align.Center;
                _shape.style.justifyContent = Justify.Center;
                _shape.style.borderTopLeftRadius = ShapeRadius;
                _shape.style.borderTopRightRadius = ShapeRadius;
                _shape.style.borderBottomLeftRadius = ShapeRadius;
                _shape.style.borderBottomRightRadius = ShapeRadius;
                Add(_shape);

                _glyph = new Image { pickingMode = PickingMode.Ignore, tintColor = GlyphIdle };
                _shape.Add(_glyph);
                SetGlyph(glyph);

                _toBack = WithAlpha(hover, 0f);
                _toInk = GlyphIdle;
                _shape.style.backgroundColor = _toBack;

                this.AddManipulator(new Clickable(() =>
                {
                    // Minimizing takes the window from under the pointer, so no leave event follows.
                    _inside = false;
                    FadeTo(WithAlpha(_hover, 0f), GlyphIdle, 0);
                    action();
                }));
                RegisterCallback<PointerEnterEvent>(_ => { _inside = true; FadeTo(hover, GlyphActive, FadeInSeconds); });
                RegisterCallback<PointerLeaveEvent>(_ => { _inside = false; FadeTo(WithAlpha(hover, 0f), GlyphIdle, FadeOutSeconds); });
                RegisterCallback<PointerDownEvent>(_ => FadeTo(pressed, GlyphActive, 0), TrickleDown.TrickleDown);
                RegisterCallback<PointerUpEvent>(_ =>
                {
                    if (_inside)
                        FadeTo(hover, GlyphActive, FadeInSeconds);
                });
                RegisterCallback<DetachFromPanelEvent>(_ => StopAnimating());
            }

            /// <summary>The texture is made in screen pixels, so it is shown one texel to one pixel.</summary>
            public void SetGlyph(Texture2D glyph)
            {
                _glyph.image = glyph;
                _glyph.style.width = glyph.width / EditorGUIUtility.pixelsPerPoint;
                _glyph.style.height = glyph.height / EditorGUIUtility.pixelsPerPoint;
            }

            private void FadeTo(Color back, Color ink, double duration)
            {
                _fromBack = _shape.style.backgroundColor.value;
                _fromInk = _glyph.tintColor;
                // Fading in from nothing starts in the target's own hue, not through black.
                if (_fromBack.a <= 0f)
                    _fromBack = WithAlpha(back, 0f);
                _toBack = back;
                _toInk = ink;
                _start = EditorApplication.timeSinceStartup;
                _duration = duration;

                if (!_animating)
                {
                    _animating = true;
                    EditorApplication.update += Step;
                }
                Step();
            }

            private void Step()
            {
                float t = _duration <= 0 ? 1f
                    : Mathf.Clamp01((float)((EditorApplication.timeSinceStartup - _start) / _duration));
                float eased = 1f - (1f - t) * (1f - t);
                _shape.style.backgroundColor = Color.Lerp(_fromBack, _toBack, eased);
                _glyph.tintColor = Color.Lerp(_fromInk, _toInk, eased);
                if (t >= 1f)
                    StopAnimating();
                RepaintToolbar();
            }

            private void StopAnimating()
            {
                if (!_animating)
                    return;
                _animating = false;
                EditorApplication.update -= Step;
            }

            private static Color WithAlpha(Color color, float alpha) => new Color(color.r, color.g, color.b, alpha);
        }

        private static void ToggleMaximized()
        {
            IntPtr window = UnityMainWindow.Handle;
            if (window != IntPtr.Zero)
                SystemCommand(IsZoomed(window) ? ScRestore : ScMaximize);
        }

        // Posted, not sent: the command runs from Unity's own message loop after this UI event
        // has finished, exactly as if the title bar button had been pressed.
        private static void SystemCommand(int command)
        {
            IntPtr window = UnityMainWindow.Handle;
            if (window != IntPtr.Zero)
                PostMessage(window, WmSysCommand, new IntPtr(command), IntPtr.Zero);
        }

        // ---------------------------------------------------------------- dragging

        private static void OnToolbarPointerDown(PointerDownEvent evt)
        {
            if (!Enabled || evt.button != 0 || IsOnControl(evt.target as VisualElement))
                return;

            IntPtr window = UnityMainWindow.Handle;
            if (window == IntPtr.Zero)
                return;

            evt.StopPropagation();

            // The strip's top edge resizes, like a title bar's top edge.
            bool resize = evt.localPosition.y < ResizeBand && !IsZoomed(window);

            if (evt.clickCount == 2 && !resize)
            {
                ToggleMaximized();
                return;
            }

            // Hand the press to Windows as a press on the title bar (or its top edge): it runs its
            // own move or size loop.
            GetCursorPos(out Point cursor);
            _releaseTarget = WindowFromPoint(cursor);
            ReleaseCapture();
            PostMessage(window, WmNcLButtonDown, new IntPtr(resize ? HtTop : HtCaption),
                new IntPtr((cursor.Y << 16) | (cursor.X & 0xFFFF)));
        }

        /// <summary>
        /// Windows' move loop consumes the button release, so the view that got the press never
        /// hears it and Unity keeps treating the mouse as held (which, among other things, defers
        /// script reloads). Once the button is physically up, the release is delivered to that view.
        /// </summary>
        private static void ReleaseAfterMove()
        {
            if (_releaseTarget == IntPtr.Zero || (GetAsyncKeyState(VkLButton) & 0x8000) != 0)
                return;

            IntPtr target = _releaseTarget;
            _releaseTarget = IntPtr.Zero;

            GetCursorPos(out Point cursor);
            ScreenToClient(target, ref cursor);
            PostMessage(target, WmLButtonUp, IntPtr.Zero, new IntPtr((cursor.Y << 16) | (cursor.X & 0xFFFF)));
        }

        // Toolbar elements (buttons, fields, labels) and our own buttons keep their clicks.
        private static bool IsOnControl(VisualElement element)
        {
            for (VisualElement e = element; e != null && e != _root; e = e.hierarchy.parent)
            {
                if (e.ClassListContains("unity-editor-toolbar-element") || e.ClassListContains(ButtonClass)
                    || e is Button || e is IBindable)
                    return true;
            }
            return false;
        }

        // ---------------------------------------------------------------- icons

        /// <summary>
        /// Thin caption glyphs drawn at the exact number of screen pixels they cover, with straight
        /// lines on the pixel grid, so nothing is resampled and they stay sharp at any scaling.
        /// </summary>
        private static class Icons
        {
            private static Texture2D _minimize, _maximize, _restore, _close;
            private static float _scale;

            private static int Size => Mathf.RoundToInt(GlyphSize * EditorGUIUtility.pixelsPerPoint);
            private static float Line => Mathf.Max(1f, Mathf.Round(EditorGUIUtility.pixelsPerPoint));

            public static Texture2D Minimize => Get(ref _minimize, (p, n, w) =>
            {
                float y = Mathf.Floor(n / 2f) + w / 2f;
                return Segment(p, w / 2f, y, n - w / 2f, y);
            });

            public static Texture2D Maximize => Get(ref _maximize, (p, n, w) =>
                Box(p, w / 2f, w / 2f, n - w / 2f, n - w / 2f, 2f * w));

            public static Texture2D Restore => Get(ref _restore, (p, n, w) =>
            {
                float near = w / 2f, far = n - w / 2f, inset = Mathf.Round(n * 0.2f);
                float front = Box(p, near, near + inset, far - inset, far, 1.5f * w);
                float back = Mathf.Min(Segment(p, near + inset, near, far, near), Segment(p, far, near, far, far - inset));
                return Mathf.Min(front, back);
            });

            public static Texture2D Close => Get(ref _close, (p, n, w) => Mathf.Min(
                Segment(p, w / 2f, w / 2f, n - w / 2f, n - w / 2f),
                Segment(p, n - w / 2f, w / 2f, w / 2f, n - w / 2f)));

            private static Texture2D Get(ref Texture2D cached, Func<Vector2, float, float, float> distance)
            {
                if (_scale != EditorGUIUtility.pixelsPerPoint)
                {
                    _scale = EditorGUIUtility.pixelsPerPoint;
                    _minimize = _maximize = _restore = _close = null;
                }
                if (cached)
                    return cached;

                int size = Size;
                float line = Line;
                var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
                {
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                };

                var pixels = new Color[size * size];
                for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    // Texture rows run bottom-up; the shapes are written top-down.
                    float d = distance(new Vector2(x + 0.5f, size - y - 0.5f), size, line);
                    pixels[y * size + x] = new Color(1f, 1f, 1f, Mathf.Clamp01(line / 2f + 0.5f - d));
                }

                texture.SetPixels(pixels);
                texture.Apply(false, true);
                return cached = texture;
            }

            private static float Segment(Vector2 p, float ax, float ay, float bx, float by)
            {
                var a = new Vector2(ax, ay);
                Vector2 ab = new Vector2(bx, by) - a;
                float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
                return Vector2.Distance(p, a + ab * t);
            }

            // Distance to the outline of a rectangle with rounded corners.
            private static float Box(Vector2 p, float x0, float y0, float x1, float y1, float radius)
            {
                float qx = Mathf.Abs(p.x - (x0 + x1) / 2f) - ((x1 - x0) / 2f - radius);
                float qy = Mathf.Abs(p.y - (y0 + y1) / 2f) - ((y1 - y0) / 2f - radius);
                float outside = new Vector2(Mathf.Max(qx, 0f), Mathf.Max(qy, 0f)).magnitude;
                return Mathf.Abs(outside + Mathf.Min(Mathf.Max(qx, qy), 0f) - radius);
            }
        }

        // ---------------------------------------------------------------- Win32

        private const int GwlStyle = -16;
        private const int GwlWndProc = -4;
        private const long WsCaption = 0x00C00000;
        private const uint WmNcCalcSize = 0x0083;
        private const uint WmNcDestroy = 0x0082;
        private const uint WmWindowPosChanging = 0x0046;
        private const uint SwpStateChanged = 0x8000;
        private const int WindowPosX = 16; // WINDOWPOS: two handles, then x, y, cx, cy, flags
        private const int SmCyFrame = 33;
        private const int SmCxPaddedBorder = 92;
        private const int HtTop = 12;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpFrameChanged = 0x0020;
        private const uint WmSysCommand = 0x0112;
        private const uint WmNcLButtonDown = 0x00A1;
        private const uint WmLButtonUp = 0x0202;
        private const int VkLButton = 0x01;
        private const int HtCaption = 2;
        private const int ScMinimize = 0xF020;
        private const int ScMaximize = 0xF030;
        private const int ScRestore = 0xF120;
        private const int ScClose = 0xF060;

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X;
            public int Y;
        }

        private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
        private static extern IntPtr CallWindowProc(IntPtr previous, IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetricsForDpi(int index, uint dpi);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point point);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hwnd, ref Point point);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point point);
    }
}
#endif
