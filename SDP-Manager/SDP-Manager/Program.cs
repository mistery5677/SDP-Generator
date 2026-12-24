using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading.Tasks;
using SdpManager;           // FlowConfig, FlowRole, Configurators
using SdpManager.Decklink;  // DecklinkDevice

namespace SDP_Manager
{
    internal class Program
    {
        static readonly List<string> generatedSdpFiles = new List<string>();

        static async Task Main(string[] args)
        {
            PrintTitle();

            try
            {
                while (true)
                {
                    Console.WriteLine();
                    Console.WriteLine("========== MAIN MENU ==========");
                    Console.WriteLine("  1) Configure a flow / generate an SDP");
                    Console.WriteLine("  2) Exit");
                    string option = AskValidated("Choose an option (1/2)",
                        s => s == "1" || s == "2", "Enter 1 or 2.");

                    if (option == "2") break;

                    await ConfigureOneAsync();
                }

                Console.WriteLine();
                if (generatedSdpFiles.Count > 0)
                {
                    Console.WriteLine("SDP files generated in this session:");
                    foreach (string path in generatedSdpFiles)
                    {
                        Console.WriteLine("  " + path);
                    }
                    if (AskChoice("Delete these generated SDP .txt files before closing? (y/n)", "y", "n") == "y")
                    {
                        DeleteGeneratedSdpFiles();
                    }
                }
                Console.WriteLine("Closing SDP-Manager...");
            }
            finally
            {
                Configurators.ReleaseNative();
            }
        }

        static async Task ConfigureOneAsync()
        {
            // List the native DeckLink boards and let the user pick the one to configure.
            int deviceIndex;
            if (!SelectBoard(out deviceIndex)) return;

            // What are we configuring and how
            FlowRole role = AskRole();
            string mode = AskChoice("Choose the option to configure the flow (native/NMOS)", "native", "nmos");

            // For native mode, pick the IP flow on the chosen board now.
            long flowId = 0;
            FlowInfo selectedFlow = new FlowInfo();
            if (mode == "native" && !SelectFlow(deviceIndex, role, out flowId, out selectedFlow)) return;

            // Network information
            string boardIp = AskValidated(
                role == FlowRole.Sender ? "Board IP (the board's own stream IP, used as the SDP source)" : "Board IP",
                Validation.IsIPv4, "Not a valid IPv4 address.");

            string mellanoxIp = null;
            if (mode == "nmos")
            {
                mellanoxIp = AskValidated("Mellanox IP (host NIC)", Validation.IsIPv4, "Not a valid IPv4 address.");
            }

            if (!TestConnection(boardIp))
            {
                Console.WriteLine("Warning: the board did not answer a ping (some boards block ICMP).");
                if (AskChoice("Continue anyway? (y/n)", "y", "n") == "n") return;
            }

            // Stream information
            string multicastIp = AskValidated("Multicast IP (224.0.0.0 - 239.255.255.255)",
                Validation.IsMulticastIPv4, "Not a valid IPv4 multicast address.");

            if (role == FlowRole.Receiver)
            {
                Console.WriteLine("Media port is the port in the sender's SDP m= line (for example m=video 16388 ...).");
            }
            string portText = AskValidated(
                role == FlowRole.Receiver
                    ? "Media port to receive (match the sender's SDP port, e.g. 16388)"
                    : "UDP port",
                Validation.IsPort, "Port must be a number from 1 to 65535.");
            int port = int.Parse(portText);
            if (port % 2 != 0)
            {
                Console.WriteLine("Note: RTP ports are conventionally even numbers.");
            }

            // For a receiver the SDP describes the REMOTE sender, so its source IP is needed.
            string sourceIp = boardIp;
            if (role == FlowRole.Receiver)
            {
                sourceIp = AskValidated("IP of the remote sender you want to receive from",
                    Validation.IsIPv4, "Not a valid IPv4 address.");
            }

            string streamName = Ask(
                "Stream name / SDP file name (saved as <name>.txt)",
                DefaultSdpName(role, mode, selectedFlow));
            string ptpClock = Ask("PTP clock for ts-refclk ('traceable' or '<gmid>:<domain>')", "traceable");

            // Build the SDP from the template
            string sdp;
            string savedSdpPath;
            try
            {
                string template = (mode == "native" && role == FlowRole.Receiver)
                    ? SdpBuilder.LoadReceiverTemplate(selectedFlow.RawType, "sdp_template.sdp")
                    : SdpBuilder.LoadTemplate("sdp_template.sdp");
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var values = new Dictionary<string, string>
                {
                    { "session_id", now.ToString() },
                    { "session_version", now.ToString() },
                    { "source_ip", sourceIp },
                    { "stream_name", streamName },
                    { "port", port.ToString() },
                    { "multicast_ip", multicastIp },
                    { "ttl", "64" },
                    { "ptp_clock", ptpClock }
                };
                sdp = SdpBuilder.Fill(template, values);
                savedSdpPath = SaveSdpFile(streamName, sdp);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Could not build/save the SDP: " + ex.Message);
                return;
            }

            Console.WriteLine();
            Console.WriteLine("---------------- SDP ----------------");
            Console.WriteLine(sdp);
            Console.WriteLine("-------------------------------------");
            Console.WriteLine("Saved SDP to: " + savedSdpPath);
            if (mellanoxIp != null) Console.WriteLine("Mellanox IP: " + mellanoxIp);

            if (AskChoice("Apply this configuration? (y/n)", "y", "n") == "n")
            {
                Console.WriteLine("Cancelled.");
                return;
            }

            // Apply
            if (mode == "native")
            {
                var cfg = new FlowConfig(role, deviceIndex, flowId, "", sdp, multicastIp, port);
                Configurators.ConfigureNative(cfg);
            }
            else
            {
                string nmosAddress = Ask("NMOS node address (ip:port)", null);
                string nmosUrl = nmosAddress.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? nmosAddress
                    : "http://" + nmosAddress;

                string nmosId = AskValidated(
                    "NMOS ID (UUID) of the " + (role == FlowRole.Sender ? "sender" : "receiver"),
                    Validation.IsGuid, "Not a valid UUID.");

                bool dryRun = AskChoice("Dry run? Only print the request, send nothing (y/n)", "y", "n") == "y";

                if (!dryRun && !await Configurators.TestConnectionAsync(nmosUrl))
                {
                    Console.WriteLine("Could not reach the NMOS node.");
                    return;
                }

                var cfg = new FlowConfig(role, 0, 0, nmosId, sdp, multicastIp, port);
                await Configurators.ConfigureNmosAsync(cfg, nmosUrl, dryRun);
            }

            if (mode == "native" && Configurators.NativeReceiverActive)
            {
                Console.WriteLine("Receiver configuration remains active while this app stays open.");
            }
            Console.WriteLine("Ready for the next configuration.");
        }

        // ------------------------------------------------------------ SDP file storage
        static string DefaultSdpName(FlowRole role, string mode, FlowInfo selectedFlow)
        {
            string direction = role == FlowRole.Sender ? "output" : "input";
            string essence = "video";
            if (mode == "native")
            {
                switch (selectedFlow.RawType)
                {
                    case 1: essence = "audio"; break;
                    case 2: essence = "anc"; break;
                }
            }
            return "Decklink-" + direction + "-" + essence;
        }

        static string SaveSdpFile(string streamName, string sdp)
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SDPs");
            Directory.CreateDirectory(dir);

            string baseName = SanitizeFileName(streamName);
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "sdp";

            string path = Path.Combine(dir, baseName + ".txt");
            int suffix = 2;
            while (File.Exists(path))
            {
                path = Path.Combine(dir, baseName + "-" + suffix + ".txt");
                suffix++;
            }

            File.WriteAllText(path, sdp, new UTF8Encoding(false));
            generatedSdpFiles.Add(path);
            return path;
        }

        static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            string result = name.Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                result = result.Replace(c, '_');
            }
            return result;
        }

        static void DeleteGeneratedSdpFiles()
        {
            int deleted = 0;
            foreach (string path in generatedSdpFiles)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        deleted++;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Could not delete " + path + ": " + ex.Message);
                }
            }
            generatedSdpFiles.Clear();

            try
            {
                string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SDPs");
                if (Directory.Exists(dir) && Directory.GetFiles(dir).Length == 0)
                {
                    Directory.Delete(dir);
                }
            }
            catch
            {
                // Keeping an empty folder is harmless.
            }

            Console.WriteLine("Deleted " + deleted + " generated SDP file(s).");
        }

        // ------------------------------------------------------------ board / flow selection
        static bool SelectBoard(out int deviceIndex)
        {
            deviceIndex = 0;
            try
            {
                IReadOnlyList<DeviceInfo> devices = Configurators.ListBoards();
                if (devices.Count == 0)
                {
                    Console.WriteLine("No DeckLink boards found (is the Desktop Video driver installed, and is a board plugged in?).");
                    return false;
                }

                Console.WriteLine("Blackmagic boards found:");
                foreach (DeviceInfo d in devices) Console.WriteLine("  " + d);

                var validIndexes = devices.Select(d => d.Index.ToString()).ToList();
                string idx = AskValidated("Board index to configure", s => validIndexes.Contains(s), "Pick one of the listed indexes.");
                deviceIndex = int.Parse(idx);
                return true;
            }
            catch (BmException ex)
            {
                Console.WriteLine("Could not list boards: " + ex.Message);
                return false;
            }
        }

        static bool SelectFlow(int deviceIndex, FlowRole role, out long flowId, out FlowInfo selectedFlow)
        {
            flowId = 0;
            selectedFlow = new FlowInfo();
            try
            {
                IReadOnlyList<FlowInfo> flows = Configurators.ListFlows(deviceIndex);
                if (flows.Count == 0)
                {
                    Console.WriteLine("This board reports no IP flows.");
                    return false;
                }

                Console.WriteLine("IP flows on board " + deviceIndex + ":");
                foreach (FlowInfo f in flows) Console.WriteLine("  " + f);

                var validIds = flows.Select(f => f.Id.ToString()).ToList();
                string id = AskValidated("Flow id to configure", s => validIds.Contains(s), "Pick one of the listed flow ids.");
                flowId = long.Parse(id);

                FlowInfo chosen = flows[validIds.IndexOf(id)];
                selectedFlow = chosen;
                int expectedDirection = role == FlowRole.Sender ? 0 : 1;
                if (chosen.RawDirection != expectedDirection)
                {
                    Console.WriteLine("Warning: the selected flow is " + chosen.DirectionName +
                                      " but you are configuring a " + (role == FlowRole.Sender ? "sender" : "receiver") + ".");
                    if (AskChoice("Continue anyway? (y/n)", "y", "n") == "n") return false;
                }
                return true;
            }
            catch (BmException ex)
            {
                Console.WriteLine("Could not list flows: " + ex.Message);
                return false;
            }
        }

        // ------------------------------------------------------------ connectivity
        public static bool TestConnection(string ip)
        {
            try
            {
                using (var ping = new Ping())
                {
                    PingReply reply = ping.Send(ip, 2000);
                    return reply.Status == IPStatus.Success;
                }
            }
            catch (PingException)
            {
                return false;
            }
        }

        // ------------------------------------------------------------ console helpers
        public static void PrintTitle()
        {
            Console.WriteLine(@"
         _   ____  ____  ____    __  __    _    _   _    _    ____ _____ ____    _ 
        | | / ___||  _ \|  _ \  |  \/  |  / \  | \ | |  / \  / ___| ____|  _ \  | |
        | | \___ \| | | | |_) | | |\/| | / _ \ |  \| | / _ \| |  _|  _| | |_) | | |
        |_|  ___) | |_| |  __/  | |  | |/ ___ \| |\  |/ ___ \ |_| | |___|  _ <  |_|
        (_) |____/|____/|_|     |_|  |_/_/   \_\_| \_/_/   \_\____|_____|_| \_\ (_)
            ");
        }

        public static string GetUserInformation(string question)
        {
            Console.WriteLine(question);
            string answer = Console.ReadLine();
            return (answer ?? "").Trim();
        }

        /// <summary>Free text with an optional default (used when the user just presses Enter).</summary>
        static string Ask(string question, string defaultValue)
        {
            while (true)
            {
                string text = defaultValue == null ? question : question + " [" + defaultValue + "]";
                string answer = GetUserInformation(text);
                if (answer.Length > 0)
                {
                    return answer;
                }
                if (defaultValue != null)
                {
                    return defaultValue;
                }
                Console.WriteLine("This value is required.");
            }
        }

        /// <summary>Repeats the question until the validator accepts the answer.</summary>
        static string AskValidated(string question, Func<string, bool> isValid, string errorMessage)
        {
            while (true)
            {
                string answer = GetUserInformation(question);
                if (isValid(answer))
                {
                    return answer;
                }
                Console.WriteLine(errorMessage);
            }
        }

        /// <summary>Accepts only one of the given options (case-insensitive) and returns it in lower case.</summary>
        static string AskChoice(string question, params string[] options)
        {
            while (true)
            {
                string answer = GetUserInformation(question).ToLower();
                if (options.Contains(answer))
                {
                    return answer;
                }
                Console.WriteLine("Please answer with: " + string.Join(" / ", options));
            }
        }

        static FlowRole AskRole()
        {
            string role = AskChoice("Configure a sender (board output) or a receiver (board input)? (sender/receiver)",
                                 "sender", "receiver");
            return role == "sender" ? FlowRole.Sender : FlowRole.Receiver;
        }
    }
}