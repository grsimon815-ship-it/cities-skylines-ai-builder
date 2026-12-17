using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using ColossalFramework;
using UnityEngine;

namespace AIBuilder
{
    /// <summary>
    /// Lightweight local HTTP bridge on 127.0.0.1:8765 for live two-way communication between CS1 and AI.
    /// </summary>
    public static class BridgeServer
    {
        public const string ListenUrl = "http://127.0.0.1:8765/";

        private static HttpListener _listener;
        private static Thread _workerThread;
        private static volatile bool _running;
        private static readonly AutoResetEvent _newMsgSignal = new AutoResetEvent(false);

        private static string DataDir
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Colossal Order\Cities_Skylines\Addons\Mods\AIBuilderData"
                );
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static void Start()
        {
            if (_running) return;
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add(ListenUrl);
                _listener.Start();
                _running = true;

                _workerThread = new Thread(AcceptLoop);
                _workerThread.IsBackground = true;
                _workerThread.Start();
                Debug.Log("[AIBuilder] BridgeServer listening on " + ListenUrl);
            }
            catch (Exception ex)
            {
                Debug.LogError("[AIBuilder] Failed to start BridgeServer: " + ex);
            }
        }

        public static void Stop()
        {
            _running = false;
            try { _newMsgSignal.Set(); } catch { }
            try
            {
                if (_listener != null)
                {
                    _listener.Stop();
                    _listener.Close();
                    _listener = null;
                }
            }
            catch { }
        }

        public static void NotifyNewUserMessage()
        {
            try { _newMsgSignal.Set(); } catch { }
        }

        private static void AcceptLoop()
        {
            while (_running && _listener != null)
            {
                try
                {
                    HttpListenerContext ctx = _listener.GetContext();
                    ThreadPool.QueueUserWorkItem(delegate { HandleContext(ctx); });
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private static void HandleContext(HttpListenerContext ctx)
        {
            try
            {
                string path = ctx.Request.Url.AbsolutePath.TrimEnd('/').ToLowerInvariant();
                if (string.IsNullOrEmpty(path)) path = "/";
                string method = ctx.Request.HttpMethod.ToUpperInvariant();

                if (method == "GET" && path == "/status")
                {
                    JsonObject resp = new JsonObject();
                    resp["ok"] = true;
                    resp["hasSelection"] = AreaSelectTool.CurrentSelection.HasSelection;
                    resp["selectionSummary"] = AreaSelectTool.CurrentSelection.GetSummaryLine();
                    resp["pending"] = ChatWindowUI.Instance != null ? ChatWindowUI.Instance.GetPendingMessageSnapshot() : null;
                    WriteJson(ctx.Response, 200, resp);
                    return;
                }

                if (method == "GET" && path == "/export")
                {
                    JsonObject map = ExportOnMainThread();
                    SaveDataFile("last_export.json", SimpleJson.Serialize(map));
                    WriteJson(ctx.Response, 200, map);
                    return;
                }

                if (method == "GET" && path == "/wait")
                {
                    JsonObject pending = ChatWindowUI.Instance != null ? ChatWindowUI.Instance.GetPendingMessageSnapshot() : null;
                    long pid = pending != null ? (long)pending.GetDouble("pendingId", 0) : 0;

                    if (pid == 0)
                    {
                        _newMsgSignal.WaitOne(20000);
                        if (!_running)
                        {
                            JsonObject stopped = new JsonObject();
                            stopped["hasMessage"] = false;
                            stopped["stopped"] = true;
                            WriteJson(ctx.Response, 200, stopped);
                            return;
                        }
                        pending = ChatWindowUI.Instance != null ? ChatWindowUI.Instance.GetPendingMessageSnapshot() : null;
                        pid = pending != null ? (long)pending.GetDouble("pendingId", 0) : 0;
                    }

                    JsonObject waitResp = new JsonObject();
                    if (pid != 0)
                    {
                        string text = pending.GetString("text", "");
                        if (ChatWindowUI.Instance != null) ChatWindowUI.Instance.AcknowledgePendingMessage(pid);

                        JsonObject map = ExportOnMainThread();
                        SaveDataFile("last_export.json", SimpleJson.Serialize(map));

                        waitResp["hasMessage"] = true;
                        waitResp["id"] = pid;
                        waitResp["text"] = text;
                        waitResp["freeBuild"] = ChatWindowUI.Instance != null ? ChatWindowUI.Instance.FreeBuildMode : true;
                        waitResp["map"] = map;
                    }
                    else
                    {
                        waitResp["hasMessage"] = false;
                    }
                    WriteJson(ctx.Response, 200, waitResp);
                    return;
                }

                if (method == "POST" && path == "/reply")
                {
                    JsonObject body = ReadJsonBody(ctx.Request);
                    string text = body != null ? body.GetString("text", "") : "";
                    if (!string.IsNullOrEmpty(text) && ChatWindowUI.Instance != null)
                    {
                        ChatWindowUI.Instance.EnqueueMainThread(delegate
                        {
                            ChatWindowUI.Instance.AddAIMessage(text);
                            ChatWindowUI.Instance.SetStatus("Ответ получен.");
                        });
                    }
                    JsonObject ok = new JsonObject();
                    ok["ok"] = true;
                    WriteJson(ctx.Response, 200, ok);
                    return;
                }

                if (method == "POST" && path == "/build")
                {
                    string rawBody = ReadBodyString(ctx.Request);
                    SaveDataFile("last_plan.json", rawBody);

                    JsonObject body = SimpleJson.ParseObject(rawBody);
                    if (body == null)
                    {
                        JsonObject err = new JsonObject();
                        err["ok"] = false;
                        err["error"] = "Invalid JSON body";
                        WriteJson(ctx.Response, 400, err);
                        return;
                    }

                    JsonObject plan = body.GetObject("plan") ?? body;
                    DistrictBuilder.QueuePlan(plan);

                    string reply = body.GetString("reply", "");
                    bool dryRun = body.GetBool("dryRun", false);
                    bool execute = body.GetBool("execute", true);
                    bool needMoney = body.ContainsKey("needMoney")
                        ? body.GetBool("needMoney", false)
                        : (ChatWindowUI.Instance != null ? !ChatWindowUI.Instance.FreeBuildMode : false);

                    if (!string.IsNullOrEmpty(reply) && ChatWindowUI.Instance != null)
                    {
                        ChatWindowUI.Instance.EnqueueMainThread(delegate
                        {
                            ChatWindowUI.Instance.AddAIMessage(reply);
                        });
                    }

                    if (!execute)
                    {
                        if (ChatWindowUI.Instance != null)
                        {
                            ChatWindowUI.Instance.EnqueueMainThread(delegate
                            {
                                ChatWindowUI.Instance.AddSystemMessage("План загружен. Нажмите «Построить» или «Проверить».");
                                ChatWindowUI.Instance.SetStatus("План готов к постройке.");
                            });
                        }
                        JsonObject queuedResp = new JsonObject();
                        queuedResp["ok"] = true;
                        queuedResp["queued"] = true;
                        WriteJson(ctx.Response, 200, queuedResp);
                        return;
                    }

                    ManualResetEvent doneEvt = new ManualResetEvent(false);
                    JsonObject buildRes = null;

                    DistrictBuilder.ExecutePlanAsync(plan, dryRun, needMoney, delegate(JsonObject r)
                    {
                        buildRes = r;
                        doneEvt.Set();
                    });

                    if (!doneEvt.WaitOne(15000))
                    {
                        JsonObject timeoutResp = new JsonObject();
                        timeoutResp["ok"] = false;
                        timeoutResp["error"] = "Simulation execution timed out (is the game paused on a modal?)";
                        WriteJson(ctx.Response, 504, timeoutResp);
                        return;
                    }

                    if (ChatWindowUI.Instance != null && buildRes != null)
                    {
                        string summary = buildRes.GetString("summary", "Готово.");
                        ChatWindowUI.Instance.EnqueueMainThread(delegate
                        {
                            ChatWindowUI.Instance.AddSystemMessage(summary);
                            ChatWindowUI.Instance.SetStatus("Готово.");
                        });
                    }

                    WriteJson(ctx.Response, 200, buildRes);
                    return;
                }

                if (method == "POST" && path == "/undo")
                {
                    ManualResetEvent doneEvt = new ManualResetEvent(false);
                    string msg = "";
                    DistrictBuilder.UndoLastAsync(delegate(string m)
                    {
                        msg = m;
                        doneEvt.Set();
                    });
                    doneEvt.WaitOne(10000);

                    if (ChatWindowUI.Instance != null)
                    {
                        ChatWindowUI.Instance.EnqueueMainThread(delegate
                        {
                            ChatWindowUI.Instance.AddSystemMessage(msg);
                        });
                    }
                    JsonObject resp = new JsonObject();
                    resp["ok"] = true;
                    resp["message"] = msg;
                    WriteJson(ctx.Response, 200, resp);
                    return;
                }

                JsonObject notFound = new JsonObject();
                notFound["ok"] = false;
                notFound["error"] = "Unknown endpoint";
                WriteJson(ctx.Response, 404, notFound);
            }
            catch (Exception ex)
            {
                try
                {
                    JsonObject err = new JsonObject();
                    err["ok"] = false;
                    err["error"] = ex.Message;
                    WriteJson(ctx.Response, 500, err);
                }
                catch { }
            }
        }

        private static JsonObject ExportOnMainThread()
        {
            if (ChatWindowUI.Instance == null)
            {
                return MapExporter.ExportCurrentArea();
            }

            ManualResetEvent evt = new ManualResetEvent(false);
            JsonObject result = null;
            ChatWindowUI.Instance.EnqueueMainThread(delegate
            {
                try { result = MapExporter.ExportCurrentArea(); }
                finally { evt.Set(); }
            });
            evt.WaitOne(5000);
            return result ?? new JsonObject();
        }

        private static void SaveDataFile(string fileName, string content)
        {
            try { File.WriteAllText(Path.Combine(DataDir, fileName), content, Encoding.UTF8); }
            catch { }
        }

        private static string ReadBodyString(HttpListenerRequest req)
        {
            using (StreamReader sr = new StreamReader(req.InputStream, Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        private static JsonObject ReadJsonBody(HttpListenerRequest req)
        {
            return SimpleJson.ParseObject(ReadBodyString(req));
        }

        private static void WriteJson(HttpListenerResponse resp, int statusCode, object data)
        {
            string json = SimpleJson.Serialize(data);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            resp.StatusCode = statusCode;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = bytes.Length;
            resp.OutputStream.Write(bytes, 0, bytes.Length);
            resp.OutputStream.Close();
        }
    }
}
