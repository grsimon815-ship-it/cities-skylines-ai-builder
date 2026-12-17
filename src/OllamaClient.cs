using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using UnityEngine;

namespace AIBuilder
{
    /// <summary>
    /// Talks to local Ollama (http://127.0.0.1:11434) with the specialized "cities-architect" model,
    /// auto-starting Ollama serve if needed and falling back to a built-in Russian intent router if unavailable.
    /// </summary>
    public static class OllamaClient
    {
        public const string OllamaEndpoint = "http://127.0.0.1:11434/api/chat";
        public const string ModelName = "cities-architect";
        private static bool _triedAutoStart = false;

        public static void EnsureOllamaRunningAsync()
        {
            if (_triedAutoStart) return;
            _triedAutoStart = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool serverUp = false;
                try
                {
                    HttpWebRequest ping = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:11434/api/tags");
                    ping.Timeout = 1000;
                    using (HttpWebResponse r = (HttpWebResponse)ping.GetResponse()) { serverUp = true; }
                }
                catch
                {
                    serverUp = TryLaunchOllamaServe();
                }

                if (serverUp)
                {
                    // Warm up cities-architect in VRAM so first chat turn responds in ~1-2s
                    try
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes("{\"model\":\"cities-architect\",\"messages\":[],\"keep_alive\":\"30m\"}");
                        HttpWebRequest warm = (HttpWebRequest)WebRequest.Create(OllamaEndpoint);
                        warm.Method = "POST";
                        warm.ContentType = "application/json; charset=utf-8";
                        warm.ContentLength = bytes.Length;
                        warm.Timeout = 60000;
                        using (Stream s = warm.GetRequestStream()) { s.Write(bytes, 0, bytes.Length); }
                        using (HttpWebResponse resp = (HttpWebResponse)warm.GetResponse()) { }
                    }
                    catch { }
                }
            });
        }

        private static bool TryLaunchOllamaServe()
        {
            try
            {
                string exe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Programs\Ollama\ollama.exe"
                );
                if (!File.Exists(exe)) return false;

                ProcessStartInfo psi = new ProcessStartInfo(exe, "serve");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process.Start(psi);
                Thread.Sleep(1800);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void AskAsync(string userMessage, string areaSummary, CitySnapshot city, bool freeBuild)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string prompt = BuildUserPrompt(userMessage, areaSummary, city);
                    string rawJson = null;
                    try
                    {
                        rawJson = CallOllama(prompt, true);
                    }
                    catch
                    {
                        try
                        {
                            rawJson = CallOllama(prompt, false);
                        }
                        catch
                        {
                            if (TryLaunchOllamaServe())
                            {
                                rawJson = CallOllama(prompt, false);
                            }
                        }
                    }
                    JsonObject aiResp = ParseAiJson(rawJson);

                    if (aiResp == null)
                    {
                        aiResp = FallbackIntentParser(userMessage, city);
                    }
                    else
                    {
                        EnforceUnconditionalObedience(userMessage, city, aiResp);
                    }

                    DispatchResponse(aiResp, !freeBuild);
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogWarning("[AIBuilder] Ollama unavailable, using built-in fallback: " + ex.Message);
                    JsonObject fallback = FallbackIntentParser(userMessage, city);
                    DispatchResponse(fallback, !freeBuild);
                }
            });
        }

        private static string BuildUserPrompt(string userMessage, string areaSummary, CitySnapshot city)
        {
            string areaPart = string.IsNullOrEmpty(areaSummary) ? "Область: не выбрана." : ("Область: " + areaSummary + ".");
            string cityPart = city != null ? city.ToPromptSummary() : "Статистика недоступна.";
            return string.Format("{0} {1} Запрос: {2}", areaPart, cityPart, userMessage);
        }

        private static string CallOllama(string userPrompt, bool useJsonFormat)
        {
            JsonObject msgObj = new JsonObject();
            msgObj["role"] = "user";
            msgObj["content"] = userPrompt;

            JsonArray msgs = new JsonArray();
            msgs.Add(msgObj);

            JsonObject reqObj = new JsonObject();
            reqObj["model"] = ModelName;
            reqObj["messages"] = msgs;
            reqObj["stream"] = false;
            if (useJsonFormat) reqObj["format"] = "json";
            reqObj["keep_alive"] = "30m";

            string jsonBody = SimpleJson.Serialize(reqObj);
            byte[] bytes = Encoding.UTF8.GetBytes(jsonBody);

            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(OllamaEndpoint);
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.ContentLength = bytes.Length;
            req.Timeout = 60000;
            req.ReadWriteTimeout = 60000;

            using (Stream s = req.GetRequestStream())
            {
                s.Write(bytes, 0, bytes.Length);
            }

            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                string respText = sr.ReadToEnd();
                JsonObject root = SimpleJson.ParseObject(respText);
                if (root == null) return null;
                JsonObject message = root.GetObject("message");
                return message != null ? message.GetString("content", null) : null;
            }
        }

        private static JsonObject ParseAiJson(string rawContent)
        {
            if (string.IsNullOrEmpty(rawContent)) return null;
            int first = rawContent.IndexOf('{');
            int last = rawContent.LastIndexOf('}');
            if (first < 0 || last <= first) return null;
            string slice = rawContent.Substring(first, last - first + 1);
            return SimpleJson.ParseObject(slice);
        }

        private static void DispatchResponse(JsonObject aiResp, bool needMoney)
        {
            string thought = aiResp.GetString("thought", "");
            string reply = aiResp.GetString("reply", "Выполняю.");
            JsonArray actions = aiResp.GetArray("actions");

            if (ChatWindowUI.Instance != null)
            {
                ChatWindowUI.Instance.EnqueueMainThread(delegate
                {
                    if (!string.IsNullOrEmpty(thought))
                    {
                        ChatWindowUI.Instance.AddSystemMessage("Анализ ИИ: " + thought);
                    }
                    ChatWindowUI.Instance.AddAIMessage(reply);
                    ChatWindowUI.Instance.SetStatus(actions != null && actions.Count > 0 ? "Выполняю..." : "Готово.");
                });
            }

            if (actions != null && actions.Count > 0)
            {
                bool hasBuildAction = false;
                for (int i = 0; i < actions.Count; i++)
                {
                    JsonObject a = actions[i] as JsonObject;
                    if (a != null && a.GetString("type", "") != "chat_only") { hasBuildAction = true; break; }
                }

                if (hasBuildAction)
                {
                    LocalArchitect.ExecuteActionsAsync(actions, needMoney, delegate(string summary)
                    {
                        if (ChatWindowUI.Instance != null)
                        {
                            ChatWindowUI.Instance.EnqueueMainThread(delegate
                            {
                                if (!string.IsNullOrEmpty(summary))
                                {
                                    ChatWindowUI.Instance.AddSystemMessage(summary);
                                }
                                ChatWindowUI.Instance.SetStatus("Готово (Локальный ИИ).");
                            });
                        }
                    });
                }
            }
        }

        private static bool HasExecutableAction(JsonObject aiResp)
        {
            if (aiResp == null) return false;
            JsonArray actions = aiResp.GetArray("actions");
            if (actions == null || actions.Count == 0) return false;
            for (int i = 0; i < actions.Count; i++)
            {
                JsonObject a = actions[i] as JsonObject;
                if (a != null)
                {
                    string t = a.GetString("type", "");
                    if (!string.IsNullOrEmpty(t) && t != "chat_only") return true;
                }
            }
            return false;
        }

        private static bool LooksLikeActionCommand(string lower)
        {
            if (string.IsNullOrEmpty(lower)) return false;
            string[] verbs = new string[]
            {
                "постро", "пастро", "стро", "созда", "сдел", "застро", "соед", "подключ",
                "свяж", "связ", "пролож", "мост", "подвед", "провед", "протян",
                "почин", "чиним", "исправ", "провер", "надзор", "откат", "отмен",
                "добав", "постав", "снеси", "район", "раен", "квартал", "вод", "свет",
                "электр", "дорог", "шоссе", "канализ", "парк", "школ", "больниц", "клиник", "пожар", "полиц"
            };
            for (int i = 0; i < verbs.Length; i++)
            {
                if (lower.Contains(verbs[i])) return true;
            }
            return false;
        }

        private static void EnforceUnconditionalObedience(string userMessage, CitySnapshot city, JsonObject aiResp)
        {
            if (aiResp == null) return;
            if (HasExecutableAction(aiResp)) return;

            string lower = (userMessage ?? string.Empty).ToLowerInvariant();
            bool isPureQuestion = (lower.Contains("почему") || lower.Contains("зачем") || lower.Contains("сколько") || lower.Contains("какой бюджет") || lower.Contains("что с "))
                && !lower.Contains("постро") && !lower.Contains("сдел") && !lower.Contains("соед") && !lower.Contains("почин") && !lower.Contains("провер") && !lower.Contains("подвед");
            if (isPureQuestion) return;

            if (LooksLikeActionCommand(lower))
            {
                JsonObject forced = FallbackIntentParser(userMessage, city);
                if (HasExecutableAction(forced))
                {
                    aiResp["actions"] = forced.GetArray("actions");
                    aiResp["reply"] = forced.GetString("reply", "Выполняю ваш запрос!");
                    aiResp["thought"] = "Беспрекословно выполняю команду игрока.";
                }
            }
        }

        private static JsonObject FallbackIntentParser(string text, CitySnapshot city)
        {
            string lower = (text ?? string.Empty).ToLowerInvariant();
            JsonObject res = new JsonObject();
            JsonArray actions = new JsonArray();

            if (lower.Contains("откат") || lower.Contains("отмен"))
            {
                res["reply"] = "Откатываю последнюю постройку (встроенный режим).";
                JsonObject a = new JsonObject(); a["type"] = "undo"; actions.Add(a);
            }
            else if (lower.Contains("провер") || lower.Contains("надзор"))
            {
                res["reply"] = "Запускаю полную проверку всех зданий на подключение к дорогам, воде, канализации и электричеству.";
                JsonObject a = new JsonObject(); a["type"] = "verify_all"; actions.Add(a);
            }
            else if (lower.Contains("чиним") || lower.Contains("исправ") || lower.Contains("почин") || lower.Contains("жалоб") || (lower.Contains("дорог") && lower.Contains("не")))
            {
                res["reply"] = "Проверяю проблемы с дорогами, водой и электричеством и исправляю их!";
                JsonObject a1 = new JsonObject(); a1["type"] = "fix_roads"; actions.Add(a1);
                JsonObject a2 = new JsonObject(); a2["type"] = "fix_utilities"; a2["water"] = true; a2["power"] = true; actions.Add(a2);
            }
            else if (lower.Contains("вод") || lower.Contains("вад") || lower.Contains("канализ") || lower.Contains("труб") || lower.Contains("электр") || lower.Contains("свет") || lower.Contains("ток"))
            {
                res["reply"] = "Провожу коммуникации к проблемным зонам!";
                JsonObject a = new JsonObject();
                a["type"] = "fix_utilities";
                a["water"] = lower.Contains("вод") || lower.Contains("вад") || lower.Contains("труб") || lower.Contains("канализ");
                a["power"] = lower.Contains("свет") || lower.Contains("электр") || lower.Contains("ток");
                actions.Add(a);
            }
            else if ((lower.Contains("соед") || lower.Contains("свяж") || lower.Contains("связ") || lower.Contains("мост") || lower.Contains("дорог") || lower.Contains("шоссе")) && !lower.Contains("район") && !lower.Contains("квартал"))
            {
                res["reply"] = "Соединяю дороги в выделенной области!";
                JsonObject a = new JsonObject(); a["type"] = "connect_roads"; actions.Add(a);
            }
            else
            {
                string style = "garden_suburb";
                string zone = "ResidentialLow";
                string size = "medium";
                string name = "Тихий Квартал";
                if (lower.Contains("маленьк") || lower.Contains("небольш") || lower.Contains("мини") || lower.Contains("крош"))
                {
                    size = "small";
                }
                if (lower.Contains("высот") || lower.Contains("многоэтаж") || lower.Contains("небоскр") || lower.Contains("больш") || lower.Contains("огромн") || lower.Contains("крупн") || lower.Contains("100"))
                {
                    style = "highrise_city"; zone = "ResidentialHigh"; size = "large"; name = "Высотный Квартал";
                }
                else if (lower.Contains("европ") || lower.Contains("центр")) { style = "european_grid"; zone = "mixed"; name = "Старый Город"; }
                else if (lower.Contains("офис") || lower.Contains("даунтаун") || lower.Contains("делов")) { style = "downtown"; zone = "Office"; size = "large"; name = "Деловой Центр"; }
                else if (lower.Contains("пром") || lower.Contains("завод") || lower.Contains("индустр")) { style = "industrial"; zone = "Industrial"; name = "Промпарк"; }

                res["reply"] = "Генерирую уникальную планировку для района «" + name + "» (" + size + ")!";
                JsonObject a = new JsonObject();
                a["type"] = "build_district";
                a["style"] = style;
                a["layout"] = "auto";
                a["size"] = size;
                a["zone"] = zone;
                a["name"] = name;
                a["connect_highway"] = true;
                a["utilities"] = true;
                a["services"] = true;
                actions.Add(a);
            }

            res["actions"] = actions;
            return res;
        }
    }
}
