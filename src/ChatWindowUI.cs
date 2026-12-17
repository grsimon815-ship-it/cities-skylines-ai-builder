using System;
using System.Collections.Generic;
using ColossalFramework;
using ColossalFramework.UI;
using UnityEngine;

namespace AIBuilder
{
    public sealed class ChatMessageEntry
    {
        public long Id;
        public string Sender; // "user", "ai", "system"
        public string Text;
        public string Timestamp;
    }

    /// <summary>
    /// Native ColossalFramework.UI in-game chat panel with area selection, status bar, and build controls.
    /// </summary>
    public sealed class ChatWindowUI : MonoBehaviour
    {
        private static ChatWindowUI _instance;
        public static ChatWindowUI Instance { get { return _instance; } }

        private UIButton _toggleButton;
        private UIPanel _panel;
        private UILabel _areaLabel;
        private UILabel _statusLabel;
        private UIScrollablePanel _chatScroll;
        private UITextField _inputField;
        private UIButton _sendButton;
        private UIButton _selectBtn;
        private UIButton _clearSelBtn;
        private UIButton _buildBtn;
        private UIButton _dryRunBtn;
        private UIButton _undoBtn;
        private UIButton _freeBuildToggle;
        private UIButton _aiModeToggle;

        private readonly object _queueLock = new object();
        private readonly Queue<Action> _mainThreadQueue = new Queue<Action>();
        private readonly List<ChatMessageEntry> _messages = new List<ChatMessageEntry>();
        private long _nextMessageId = 1;
        private long _lastPendingUserMsgId = 0;
        private string _lastPendingUserMsgText = string.Empty;
        private float _lastSubmitTime = -10f;

        public bool UseLocalAI = true;

        private static void LogUiDebug(string msg)
        {
            try
            {
                string dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Colossal Order\Cities_Skylines\Addons\Mods\AIBuilderData"
                );
                if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
                string line = string.Format("[{0}] {1}{2}", DateTime.Now.ToString("HH:mm:ss.fff"), msg, Environment.NewLine);
                System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "ui_debug.log"), line, System.Text.Encoding.UTF8);
            }
            catch { }
        }

        public bool FreeBuildMode = true;
        public bool HasPendingPlan { get { return DistrictBuilder.HasQueuedPlan; } }

        public static void Create()
        {
            if (_instance != null) return;
            UIView view = UIView.GetAView();
            if (view == null) return;

            GameObject go = new GameObject("AIBuilderChatUI");
            go.transform.parent = view.transform;
            _instance = go.AddComponent<ChatWindowUI>();
            _instance.BuildUI(view);
        }

        public static void DestroyUI()
        {
            if (_instance != null)
            {
                AreaSelectTool.SelectionChanged -= _instance.OnSelectionChanged;
                Destroy(_instance.gameObject);
                _instance = null;
            }
        }

        public void EnqueueMainThread(Action action)
        {
            if (action == null) return;
            lock (_queueLock)
            {
                _mainThreadQueue.Enqueue(action);
            }
        }

        private void Update()
        {
            // Hotkey: Ctrl + Shift + A toggles chat panel
            if ((Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl)) &&
                (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)) &&
                Input.GetKeyDown(KeyCode.A))
            {
                ToggleWindow();
            }

            // Direct Enter fallback when input field is focused
            if (_panel != null && _panel.isVisible && _inputField != null && (_inputField.hasFocus || _inputField.containsFocus))
            {
                if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
                {
                    LogUiDebug("Enter key detected in Update()");
                    SubmitUserMessage(null);
                }
            }

            while (true)
            {
                Action act = null;
                lock (_queueLock)
                {
                    if (_mainThreadQueue.Count > 0) act = _mainThreadQueue.Dequeue();
                }
                if (act == null) break;
                try { act(); }
                catch (Exception ex) { Debug.LogError("[AIBuilder] UI action error: " + ex); }
            }
        }

        private void BuildUI(UIView view)
        {
            // Small floating button near top-right so player can open/close anytime
            _toggleButton = view.AddUIComponent(typeof(UIButton)) as UIButton;
            _toggleButton.name = "AIBuilderToggleButton";
            _toggleButton.text = "AI";
            _toggleButton.tooltip = "AI Архитектор (Ctrl+Shift+A)";
            _toggleButton.width = 44f;
            _toggleButton.height = 36f;
            _toggleButton.normalBgSprite = "ButtonMenu";
            _toggleButton.hoveredBgSprite = "ButtonMenuHovered";
            _toggleButton.pressedBgSprite = "ButtonMenuPressed";
            _toggleButton.textColor = new Color32(235, 245, 255, 255);
            _toggleButton.hoveredTextColor = new Color32(120, 220, 255, 255);
            _toggleButton.textScale = 0.95f;
            _toggleButton.relativePosition = new Vector3(view.fixedWidth - 110f, 52f);
            _toggleButton.eventClick += delegate { ToggleWindow(); };

            // Main draggable window
            _panel = view.AddUIComponent(typeof(UIPanel)) as UIPanel;
            _panel.name = "AIBuilderChatPanel";
            _panel.backgroundSprite = "MenuPanel2";
            _panel.color = new Color32(255, 255, 255, 245);
            _panel.width = 430f;
            _panel.height = 540f;
            _panel.relativePosition = new Vector3(view.fixedWidth - 450f, 96f);
            _panel.isVisible = true;

            // Drag handle across header
            UIDragHandle drag = _panel.AddUIComponent<UIDragHandle>();
            drag.target = _panel;
            drag.constrainToScreen = true;
            drag.width = _panel.width - 42f;
            drag.height = 38f;
            drag.relativePosition = Vector3.zero;

            UILabel title = _panel.AddUIComponent<UILabel>();
            title.text = "AI Архитектор";
            title.textScale = 1.0f;
            title.textColor = new Color32(220, 238, 255, 255);
            title.relativePosition = new Vector3(14f, 10f);

            UIButton closeBtn = CreateButton(_panel, "—", 28f, 24f, _panel.width - 36f, 7f);
            closeBtn.tooltip = "Свернуть (Ctrl+Shift+A)";
            closeBtn.eventClick += delegate { SetWindowVisible(false); };

            // Area selection bar
            UIPanel areaBar = _panel.AddUIComponent<UIPanel>();
            areaBar.backgroundSprite = "GenericPanel";
            areaBar.color = new Color32(26, 32, 42, 210);
            areaBar.width = _panel.width - 20f;
            areaBar.height = 60f;
            areaBar.relativePosition = new Vector3(10f, 42f);

            _areaLabel = areaBar.AddUIComponent<UILabel>();
            _areaLabel.width = areaBar.width - 16f;
            _areaLabel.autoSize = false;
            _areaLabel.height = 20f;
            _areaLabel.textScale = 0.78f;
            _areaLabel.textColor = new Color32(180, 220, 255, 255);
            _areaLabel.relativePosition = new Vector3(8f, 6f);

            _selectBtn = CreateButton(areaBar, "Выделить область", 136f, 26f, 8f, 28f);
            _selectBtn.textScale = 0.78f;
            _selectBtn.eventClick += delegate
            {
                AreaSelectTool.Activate();
                AddSystemMessage("Режим выделения: зажмите ЛКМ на земле и протяните прямоугольник.");
            };

            _clearSelBtn = CreateButton(areaBar, "Сброс", 66f, 26f, 150f, 28f);
            _clearSelBtn.textScale = 0.78f;
            _clearSelBtn.eventClick += delegate
            {
                AreaSelectTool.ClearSelection();
            };

            _freeBuildToggle = CreateButton(areaBar, "[✓] Бесплатно", 96f, 26f, 222f, 28f);
            _freeBuildToggle.textScale = 0.74f;
            _freeBuildToggle.tooltip = "Не списывать деньги при строительстве по плану";
            _freeBuildToggle.eventClick += delegate
            {
                FreeBuildMode = !FreeBuildMode;
                _freeBuildToggle.text = FreeBuildMode ? "[✓] Бесплатно" : "[  ] Бюджет";
            };

            _aiModeToggle = CreateButton(areaBar, "ИИ: Локал", 82f, 26f, areaBar.width - 88f, 28f);
            _aiModeToggle.textScale = 0.74f;
            _aiModeToggle.tooltip = "Переключить: Локальный ИИ (Ollama) или Внешний мост (Antigravity)";
            _aiModeToggle.eventClick += delegate
            {
                UseLocalAI = !UseLocalAI;
                _aiModeToggle.text = UseLocalAI ? "ИИ: Локал" : "ИИ: Мост";
                SetStatus(UseLocalAI ? "Режим: Локальный ИИ (cities-architect)" : "Мост: http://127.0.0.1:8765/");
            };

            // Scrollable chat area
            UIPanel chatContainer = _panel.AddUIComponent<UIPanel>();
            chatContainer.backgroundSprite = "GenericPanel";
            chatContainer.color = new Color32(18, 22, 28, 225);
            chatContainer.width = _panel.width - 20f;
            chatContainer.height = 310f;
            chatContainer.relativePosition = new Vector3(10f, 108f);

            _chatScroll = chatContainer.AddUIComponent<UIScrollablePanel>();
            _chatScroll.atlas = view.defaultAtlas;
            _chatScroll.width = chatContainer.width - 18f;
            _chatScroll.height = chatContainer.height - 8f;
            _chatScroll.relativePosition = new Vector3(6f, 4f);
            _chatScroll.autoLayout = true;
            _chatScroll.autoLayoutDirection = LayoutDirection.Vertical;
            _chatScroll.autoLayoutPadding = new RectOffset(2, 2, 4, 4);
            _chatScroll.scrollWheelAmount = 24;
            _chatScroll.clipChildren = true;

            UIScrollbar scrollbar = chatContainer.AddUIComponent<UIScrollbar>();
            scrollbar.width = 10f;
            scrollbar.height = chatContainer.height - 8f;
            scrollbar.relativePosition = new Vector3(chatContainer.width - 12f, 4f);
            scrollbar.orientation = UIOrientation.Vertical;
            scrollbar.minValue = 0f;
            scrollbar.maxValue = 100f;
            scrollbar.incrementAmount = 10f;

            UISlicedSprite track = scrollbar.AddUIComponent<UISlicedSprite>();
            track.atlas = view.defaultAtlas;
            track.spriteName = "ScrollbarTrack";
            track.relativePosition = Vector3.zero;
            track.size = scrollbar.size;
            scrollbar.trackObject = track;

            UISlicedSprite thumb = track.AddUIComponent<UISlicedSprite>();
            thumb.atlas = view.defaultAtlas;
            thumb.spriteName = "ScrollbarThumb";
            thumb.relativePosition = Vector3.zero;
            thumb.width = 10f;
            scrollbar.thumbObject = thumb;

            _chatScroll.verticalScrollbar = scrollbar;

            // Input row
            UIPanel inputBar = _panel.AddUIComponent<UIPanel>();
            inputBar.width = _panel.width - 20f;
            inputBar.height = 36f;
            inputBar.relativePosition = new Vector3(10f, 425f);

            _inputField = inputBar.AddUIComponent<UITextField>();
            _inputField.atlas = view.defaultAtlas;
            _inputField.font = view.defaultFont;
            _inputField.width = inputBar.width - 98f;
            _inputField.height = 34f;
            _inputField.relativePosition = new Vector3(0f, 1f);
            _inputField.normalBgSprite = "TextFieldPanel";
            _inputField.hoveredBgSprite = "TextFieldPanelHovered";
            _inputField.focusedBgSprite = "TextFieldPanelHovered";
            _inputField.selectionSprite = "EmptySprite";
            _inputField.selectionBackgroundColor = new Color32(70, 130, 210, 160);
            _inputField.padding = new RectOffset(8, 8, 8, 6);
            _inputField.textScale = 0.85f;
            _inputField.textColor = new Color32(240, 246, 255, 255);
            _inputField.horizontalAlignment = UIHorizontalAlignment.Left;
            _inputField.verticalAlignment = UIVerticalAlignment.Middle;
            _inputField.canFocus = true;
            _inputField.isInteractive = true;
            _inputField.isEnabled = true;
            _inputField.readOnly = false;
            _inputField.cursorWidth = 2;
            _inputField.cursorBlinkTime = 0.45f;
            _inputField.builtinKeyNavigation = true;
            _inputField.submitOnFocusLost = true;
            _inputField.maxLength = 500;
            _inputField.text = string.Empty;
            _inputField.eventClicked += delegate { _inputField.Focus(); };
            _inputField.eventTextSubmitted += delegate(UIComponent c, string text)
            {
                if (Input.GetKey(KeyCode.Return) || Input.GetKey(KeyCode.KeypadEnter) ||
                    Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
                {
                    LogUiDebug("eventTextSubmitted via Enter fired");
                    SubmitUserMessage(text);
                }
            };

            _sendButton = CreateButton(inputBar, "Отправить", 92f, 34f, inputBar.width - 92f, 1f);
            _sendButton.textScale = 0.82f;
            _sendButton.canFocus = false;
            _sendButton.eventMouseDown += delegate(UIComponent c, UIMouseEventParameter p)
            {
                LogUiDebug("Send button eventMouseDown fired");
                p.Use();
                SubmitUserMessage(null);
            };
            _sendButton.eventClick += delegate(UIComponent c, UIMouseEventParameter p)
            {
                LogUiDebug("Send button eventClick fired");
                SubmitUserMessage(null);
            };

            // Action row
            _buildBtn = CreateButton(_panel, "Построить", 98f, 28f, 10f, 468f);
            _buildBtn.textScale = 0.78f;
            _buildBtn.eventClick += delegate { ExecuteQueuedPlan(false); };

            _dryRunBtn = CreateButton(_panel, "Надзор", 98f, 28f, 114f, 468f);
            _dryRunBtn.textScale = 0.78f;
            _dryRunBtn.tooltip = "Проверить все здания (дорога, вода, канализация, свет) и починить проблемы";
            _dryRunBtn.eventClick += delegate
            {
                if (InfrastructureWatchdog.Instance != null)
                {
                    AddSystemMessage("[Надзор] Запускаю проверку всех зданий города...");
                    InfrastructureWatchdog.Instance.RunImmediateCheck();
                }
            };

            UIButton autoWatchToggle = CreateButton(_panel, "[✓] Авто", 100f, 28f, 218f, 468f);
            autoWatchToggle.textScale = 0.76f;
            autoWatchToggle.tooltip = "Автоматически следить за водой, светом, канализацией и дорогами";
            autoWatchToggle.eventClick += delegate
            {
                if (InfrastructureWatchdog.Instance != null)
                {
                    InfrastructureWatchdog.Instance.AutoWatchEnabled = !InfrastructureWatchdog.Instance.AutoWatchEnabled;
                    autoWatchToggle.text = InfrastructureWatchdog.Instance.AutoWatchEnabled ? "[✓] Авто" : "[  ] Авто";
                }
            };

            _undoBtn = CreateButton(_panel, "Откатить", 96f, 28f, 324f, 468f);
            _undoBtn.textScale = 0.78f;
            _undoBtn.eventClick += delegate
            {
                DistrictBuilder.UndoLastAsync(delegate(string msg)
                {
                    EnqueueMainThread(delegate { AddSystemMessage(msg); });
                });
            };

            _statusLabel = _panel.AddUIComponent<UILabel>();
            _statusLabel.width = _panel.width - 20f;
            _statusLabel.autoSize = false;
            _statusLabel.height = 24f;
            _statusLabel.textScale = 0.74f;
            _statusLabel.textColor = new Color32(150, 180, 210, 255);
            _statusLabel.relativePosition = new Vector3(12f, 504f);
            _statusLabel.text = "Режим: Локальный ИИ (cities-architect)";

            AreaSelectTool.SelectionChanged += OnSelectionChanged;
            OnSelectionChanged();

            AddAIMessage("Привет! Я локальный ИИ-архитектор. Выдели участок или сразу напиши, что построить или починить в городе.");
            LogUiDebug("BuildUI completed");
        }

        private UIButton CreateButton(UIComponent parent, string text, float w, float h, float x, float y)
        {
            UIButton btn = parent.AddUIComponent<UIButton>();
            btn.text = text;
            btn.width = w;
            btn.height = h;
            btn.relativePosition = new Vector3(x, y);
            btn.normalBgSprite = "ButtonMenu";
            btn.hoveredBgSprite = "ButtonMenuHovered";
            btn.pressedBgSprite = "ButtonMenuPressed";
            btn.disabledBgSprite = "ButtonMenuDisabled";
            btn.textColor = new Color32(230, 240, 255, 255);
            btn.hoveredTextColor = new Color32(130, 225, 255, 255);
            btn.pressedTextColor = new Color32(255, 255, 255, 255);
            btn.textPadding = new RectOffset(4, 4, 2, 2);
            return btn;
        }

        private void ToggleWindow()
        {
            if (_panel == null) return;
            SetWindowVisible(!_panel.isVisible);
        }

        private void SetWindowVisible(bool visible)
        {
            if (_panel == null) return;
            _panel.isVisible = visible;
            SelectionOverlayRenderer.ShowOverlay = visible;
        }

        private void OnSelectionChanged()
        {
            if (_areaLabel == null) return;
            _areaLabel.text = AreaSelectTool.CurrentSelection.GetSummaryLine();
            if (AreaSelectTool.CurrentSelection.HasSelection)
            {
                AddSystemMessage("Выбрана область: " + AreaSelectTool.CurrentSelection.GetSummaryLine());
            }
        }

        private void SubmitUserMessage(string explicitText)
        {
            if (Time.unscaledTime - _lastSubmitTime < 0.2f) return;
            if (_inputField == null) return;

            string raw = !string.IsNullOrEmpty(explicitText) ? explicitText : _inputField.text;
            string text = (raw ?? string.Empty).Trim();
            LogUiDebug("SubmitUserMessage rawLen=" + (raw != null ? raw.Length : -1) + " trimmedLen=" + text.Length);

            if (string.IsNullOrEmpty(text))
            {
                SetStatus("Введите запрос в поле ввода перед отправкой.");
                _inputField.Focus();
                return;
            }

            _lastSubmitTime = Time.unscaledTime;
            _inputField.text = string.Empty;
            _inputField.Focus();

            long msgId;
            lock (_queueLock)
            {
                msgId = _nextMessageId++;
            }
            Debug.Log("[AIBuilder] User message #" + msgId + ": " + text);
            AddChatMessageWithId(msgId, "user", text);

            if (UseLocalAI)
            {
                SetStatus("Локальный ИИ анализирует город...");
                string areaSummary = AreaSelectTool.CurrentSelection.GetSummaryLine();
                CitySnapshot citySnap = CityDiagnostics.CaptureSnapshot();
                OllamaClient.AskAsync(text, areaSummary, citySnap, FreeBuildMode);
            }
            else
            {
                lock (_queueLock)
                {
                    _lastPendingUserMsgId = msgId;
                    _lastPendingUserMsgText = text;
                }
                SetStatus("Ожидаю ответ моста...");
                BridgeServer.NotifyNewUserMessage();
            }
        }

        public void ExecuteQueuedPlan(bool dryRun)
        {
            if (!DistrictBuilder.HasQueuedPlan)
            {
                AddSystemMessage("Нет загруженного плана. Сначала отправьте запрос в чат.");
                return;
            }
            SetStatus(dryRun ? "Проверка плана..." : "Строительство района...");
            DistrictBuilder.ExecuteQueuedAsync(dryRun, !FreeBuildMode, delegate(string summary)
            {
                EnqueueMainThread(delegate
                {
                    AddSystemMessage(summary);
                    SetStatus("Готово.");
                });
            });
        }

        public long AddUserMessage(string text) { return AddChatMessage("user", text); }
        public long AddAIMessage(string text) { return AddChatMessage("ai", text); }
        public long AddSystemMessage(string text) { return AddChatMessage("system", text); }

        private long AddChatMessage(string sender, string text)
        {
            long id;
            lock (_queueLock)
            {
                id = _nextMessageId++;
            }
            return AddChatMessageWithId(id, sender, text);
        }

        private long AddChatMessageWithId(long id, string sender, string text)
        {
            ChatMessageEntry entry = new ChatMessageEntry();
            lock (_queueLock)
            {
                entry.Id = id;
                entry.Sender = sender;
                entry.Text = text;
                entry.Timestamp = DateTime.Now.ToString("HH:mm:ss");
                _messages.Add(entry);
                if (_messages.Count > 100) _messages.RemoveAt(0);
            }

            if (_chatScroll != null)
            {
                try { AppendBubble(entry); }
                catch (Exception ex) { Debug.LogError("[AIBuilder] AppendBubble error: " + ex); }
            }
            return entry.Id;
        }

        private void AppendBubble(ChatMessageEntry entry)
        {
            UIView view = UIView.GetAView();
            UIPanel row = _chatScroll.AddUIComponent<UIPanel>();
            row.atlas = view != null ? view.defaultAtlas : _panel.atlas;
            row.width = _chatScroll.width - 8f;
            row.autoLayout = false;

            UILabel lbl = row.AddUIComponent<UILabel>();
            lbl.font = view != null ? view.defaultFont : _areaLabel.font;
            lbl.processMarkup = false;
            lbl.width = row.width - 12f;
            lbl.wordWrap = true;
            lbl.autoHeight = true;
            lbl.autoSize = false;
            lbl.textScale = 0.8f;

            string prefix;
            Color32 col;
            if (entry.Sender == "user")
            {
                prefix = string.Format("[{0}] Вы: ", entry.Timestamp);
                col = new Color32(150, 225, 255, 255);
            }
            else if (entry.Sender == "ai")
            {
                prefix = string.Format("[{0}] Архитектор: ", entry.Timestamp);
                col = new Color32(180, 255, 195, 255);
            }
            else
            {
                prefix = string.Format("[{0}] ", entry.Timestamp);
                col = new Color32(210, 210, 220, 230);
            }

            lbl.textColor = col;
            lbl.text = prefix + entry.Text;
            lbl.relativePosition = new Vector3(6f, 4f);
            lbl.PerformLayout();

            float h = Mathf.Max(24f, lbl.height + 8f);
            row.size = new Vector2(_chatScroll.width - 8f, h);
            row.backgroundSprite = "GenericPanel";
            row.color = entry.Sender == "user"
                ? new Color32(34, 52, 74, 175)
                : (entry.Sender == "ai" ? new Color32(30, 56, 46, 175) : new Color32(36, 40, 48, 130));

            _chatScroll.PerformLayout();
            _chatScroll.Invalidate();
            _chatScroll.ScrollToBottom();
            LogUiDebug("AppendBubble: " + entry.Sender + " h=" + h);
        }

        public void SetStatus(string status)
        {
            if (_statusLabel != null)
            {
                _statusLabel.text = status;
            }
        }

        public JsonObject GetPendingMessageSnapshot()
        {
            lock (_queueLock)
            {
                JsonObject obj = new JsonObject();
                obj["pendingId"] = _lastPendingUserMsgId;
                obj["text"] = _lastPendingUserMsgText;
                return obj;
            }
        }

        public void AcknowledgePendingMessage(long id)
        {
            lock (_queueLock)
            {
                if (_lastPendingUserMsgId == id)
                {
                    _lastPendingUserMsgId = 0;
                    _lastPendingUserMsgText = string.Empty;
                }
            }
        }
    }
}
