using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace AIBuilderCli
{
    public static class Program
    {
        private const string BaseUrl = "http://127.0.0.1:8765";

        public static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            if (args.Length == 0)
            {
                Console.WriteLine("Usage: bridge_cli.exe <status|export|wait|build <file>|reply <text>|undo>");
                return 1;
            }

            string cmd = args[0].ToLowerInvariant();
            string workDir = AppDomain.CurrentDomain.BaseDirectory;

            if (cmd == "status")
            {
                Console.WriteLine(HttpGet(BaseUrl + "/status"));
                return 0;
            }

            if (cmd == "export")
            {
                string json = HttpGet(BaseUrl + "/export");
                string outPath = Path.Combine(workDir, "last_export.json");
                File.WriteAllText(outPath, json, Encoding.UTF8);
                Console.WriteLine("Exported to: " + outPath);
                return 0;
            }

            if (cmd == "wait")
            {
                while (true)
                {
                    try
                    {
                        string json = HttpGet(BaseUrl + "/wait");
                        if (!string.IsNullOrEmpty(json) && json.IndexOf("\"hasMessage\":true", StringComparison.Ordinal) >= 0)
                        {
                            string outPath = Path.Combine(workDir, "last_request.json");
                            File.WriteAllText(outPath, json, Encoding.UTF8);
                            Console.WriteLine(outPath);
                            return 0;
                        }
                    }
                    catch
                    {
                        // Game not loaded yet or between loads; retry every 2 seconds
                        Thread.Sleep(2000);
                    }
                }
            }

            if (cmd == "build" && args.Length >= 2)
            {
                string planJson = File.ReadAllText(args[1], Encoding.UTF8);
                Console.WriteLine(HttpPost(BaseUrl + "/build", planJson));
                return 0;
            }

            if (cmd == "reply" && args.Length >= 2)
            {
                string text = args[1]
                    .Replace("\\", "\\\\")
                    .Replace("\"", "\\\"")
                    .Replace("\r", "")
                    .Replace("\n", "\\n");
                Console.WriteLine(HttpPost(BaseUrl + "/reply", "{\"text\":\"" + text + "\"}"));
                return 0;
            }

            if (cmd == "undo")
            {
                Console.WriteLine(HttpPost(BaseUrl + "/undo", "{}"));
                return 0;
            }

            Console.WriteLine("Unknown command: " + cmd);
            return 1;
        }

        private static string HttpGet(string url)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.Timeout = 30000;
            req.ReadWriteTimeout = 30000;
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        private static string HttpPost(string url, string json)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.ContentLength = bytes.Length;
            req.Timeout = 30000;
            using (Stream s = req.GetRequestStream())
            {
                s.Write(bytes, 0, bytes.Length);
            }
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }
    }
}
