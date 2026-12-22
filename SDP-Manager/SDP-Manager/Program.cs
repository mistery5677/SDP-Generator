using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using SdpManager;           // FlowConfig, FlowRole, Configurators
using SdpManager.Decklink;  // DecklinkDevice

namespace SDP_Manager
{
    internal class Program
    {
        static async Task Main(string[] args)
        {
            PrintTitle();

            // What are we configuring and how
            FlowRole role = AskRole();
            string mode = AskChoice("Choose the option to configure the flow (native/NMOS)", "native", "nmos");

            // Network information
            string boardIp = AskValidated(
                role == FlowRole.Sender ? "Board IP (the board's own stream IP, used as the SDP source)" : "Board IP",
                Validation.IsIPv4, "Not a valid IPv4 address.");

            string mellanoxIp = AskValidated("Mellanox IP (host NIC)", Validation.IsIPv4, "Not a valid IPv4 address.");

            if (!TestConnection(boardIp))
            {
                Console.WriteLine("Warning: the board did not answer a ping (some boards block ICMP).");
                if (AskChoice("Continue anyway? (y/n)", "y", "n") == "n") return;
            }

            // Stream information
            string multicastIp = AskValidated("Multicast IP (224.0.0.0 - 239.255.255.255)",
                Validation.IsMulticastIPv4, "Not a valid IPv4 multicast address.");

            string portText = AskValidated("UDP port", Validation.IsPort, "Port must be a number from 1 to 65535.");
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

            string streamName = Ask("Stream name", "SDP-Manager");
            string ptpClock = Ask("PTP clock for ts-refclk ('traceable' or '<gmid>:<domain>')", "traceable");

            // Build the SDP from the template
            string sdp;
            try
            {
                string template = SdpBuilder.LoadTemplate("sdp_template.sdp");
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
            }
            catch (Exception ex)
            {
                Console.WriteLine("Could not build the SDP: " + ex.Message);
                return;
            }

            Console.WriteLine();
            Console.WriteLine("---------------- SDP ----------------");
            Console.WriteLine(sdp);
            Console.WriteLine("-------------------------------------");
            Console.WriteLine("Mellanox IP: " + mellanoxIp);

            if (AskChoice("Apply this configuration? (y/n)", "y", "n") == "n")
            {
                Console.WriteLine("Cancelled.");
                return;
            }

            // Apply
            if (mode == "native")
            {
                int deviceIndex;
                long flowId;
                if (!SelectNativeFlow(out deviceIndex, out flowId)) return;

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

            Console.WriteLine("Done. Press Enter to exit.");
            Console.ReadLine();
        }

        // ------------------------------------------------------------ native selection
        static bool SelectNativeFlow(out int deviceIndex, out long flowId)
        {
            deviceIndex = 0;
            flowId = 0;

            DecklinkDevice.Init();
            try
            {
                IReadOnlyList<DeviceInfo> devices = DecklinkDevice.ListDevices();
                if (devices.Count == 0)
                {
                    Console.WriteLine("No DeckLink devices found (is the Desktop Video driver installed?).");
                    return false;
                }

                Console.WriteLine("DeckLink devices:");
                foreach (DeviceInfo d in devices) Console.WriteLine("  " + d);

                var validIndexes = devices.Select(d => d.Index.ToString()).ToList();
                string idx = AskValidated("Device index", s => validIndexes.Contains(s), "Pick one of the listed indexes.");
                deviceIndex = int.Parse(idx);

                using (DecklinkDevice dev = DecklinkDevice.Open(deviceIndex))
                {
                    IReadOnlyList<FlowInfo> flows = dev.ListFlows();
                    if (flows.Count == 0)
                    {
                        Console.WriteLine("This device reports no IP flows.");
                        return false;
                    }

                    Console.WriteLine("Flows (type/direction are raw SDK values, check them against the SDK header):");
                    foreach (FlowInfo f in flows) Console.WriteLine("  " + f);

                    var validIds = flows.Select(f => f.Id.ToString()).ToList();
                    string id = AskValidated("Flow id", s => validIds.Contains(s), "Pick one of the listed flow ids.");
                    flowId = long.Parse(id);
                }
                return true;
            }
            catch (BmException ex)
            {
                Console.WriteLine("Native error: " + ex.Message);
                return false;
            }
            finally
            {
                DecklinkDevice.Shutdown();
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