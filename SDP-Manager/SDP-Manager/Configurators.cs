using Newtonsoft.Json;
using SdpManager.Decklink; // BmBridge.cs
using System;
using System.Net.Http;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Xml;

namespace SdpManager
{
    public enum FlowRole { Sender, Receiver }   // Sender = board output, Receiver = board input

    /// <summary>Everything the two modes need. Built once, before the native/nmos choice.</summary>
    public class FlowConfig
    {
        public FlowRole Role { get; private set; }
        public int DeviceIndex { get; private set; }    // native mode: index from DecklinkDevice.ListDevices()
        public long SdkFlowId { get; private set; }     // native mode: flow id from DecklinkDevice.ListFlows()
        public string NmosId { get; private set; }      // nmos mode: UUID of the sender/receiver in the NMOS node
        public string Sdp { get; private set; }         // SDP already filled from your template and validated
        public string MulticastIp { get; private set; } // 
        public int Port { get; private set; }

        public FlowConfig(FlowRole role, int deviceIndex, long sdkFlowId, string nmosId,
                          string sdp, string multicastIp, int port)
        {
            Role = role;
            DeviceIndex = deviceIndex;
            SdkFlowId = sdkFlowId;
            NmosId = nmosId;
            Sdp = sdp;
            MulticastIp = multicastIp;
            Port = port;
        }
    }

    public static class Configurators
    {
        // Native flow configuration
        public static void ConfigureNative(FlowConfig config)
        {
            DecklinkDevice.Init();
            try
            {
                using (DecklinkDevice device = DecklinkDevice.Open(config.DeviceIndex))
                {
                    Console.WriteLine("Device: " + device.Name);

                    if (config.Role == FlowRole.Receiver)
                    {
                        // Write the peer SDP (the DLL reads it back and throws on mismatch), then start the flow.
                        device.SetReceiverSdp(config.SdkFlowId, config.Sdp);
                        device.EnableFlow(config.SdkFlowId, true);
                        Console.WriteLine("Receiver SDP applied and verified; flow enabled.");
                    }
                    else
                    {
                        // The SDK documentation describes READING the sender's SDP. Setting a sender's
                        // multicast address/port natively still needs to be checked in the SDK settings list.
                        string sdp = device.GetSenderSdp(config.SdkFlowId);
                        Console.WriteLine("SDP currently offered by the sender flow:");
                        Console.WriteLine(sdp);
                    }
                }
            }
            catch (BmException ex)
            {
                Console.WriteLine("Native configuration failed: " + ex.Message);
            }
            finally
            {
                DecklinkDevice.Shutdown();
            }
        }

        // NMOS flow configurator
        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        /// <summary>Simple reachability check: GET on the NMOS connection API root.</summary>
        public static async Task<bool> TestConnectionAsync(string nmosBaseUrl)
        {
            string url = nmosBaseUrl.TrimEnd('/') + "/x-nmos/connection/v1.1/";
            try
            {
                using (HttpResponseMessage resp = await Http.GetAsync(url))
                {
                    Console.WriteLine("GET " + url + " -> HTTP " + (int)resp.StatusCode);
                    return resp.IsSuccessStatusCode;
                }
            }
            catch (HttpRequestException ex)
            {
                Console.WriteLine("Connection failed: " + ex.Message);
                return false;
            }
            catch (TaskCanceledException)
            {
                Console.WriteLine("Connection timed out.");
                return false;
            }
        }

        public static async Task ConfigureNmosAsync(FlowConfig cfg, string nmosBaseUrl, bool dryRun)
        {
            string kind = cfg.Role == FlowRole.Receiver ? "receivers" : "senders";
            string url = nmosBaseUrl.TrimEnd('/') + "/x-nmos/connection/v1.1/single/" + kind + "/" + cfg.NmosId + "/staged";

            object body;
            if (cfg.Role == FlowRole.Receiver)
            {
                body = new
                {
                    master_enable = true,
                    activation = new { mode = "activate_immediate" },
                    transport_file = new { data = cfg.Sdp, type = "application/sdp" }
                };
            }
            else
            {
                body = new
                {
                    master_enable = true,
                    activation = new { mode = "activate_immediate" },
                    transport_params = new[]
                    {
                        new { destination_ip = cfg.MulticastIp, destination_port = cfg.Port }
                    }
                };
            }

            string json = JsonConvert.SerializeObject(body, Newtonsoft.Json.Formatting.Indented);

            Console.WriteLine("PATCH " + url);
            Console.WriteLine(json);
            if (dryRun)
            {
                Console.WriteLine("(dry run: nothing sent)");
                return;
            }

            try
            {
                // HttpMethod.Patch does not exist in .NET Framework: use the string constructor.
                using (var req = new HttpRequestMessage(new HttpMethod("PATCH"), url))
                {
                    req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                    using (HttpResponseMessage resp = await Http.SendAsync(req))
                    {
                        string text = await resp.Content.ReadAsStringAsync();
                        Console.WriteLine("HTTP " + (int)resp.StatusCode + " " + resp.ReasonPhrase);
                        Console.WriteLine(text);
                    }
                }
            }
            catch (HttpRequestException ex)
            {
                Console.WriteLine("NMOS request failed: " + ex.Message);
            }
            catch (TaskCanceledException)
            {
                Console.WriteLine("NMOS request timed out.");
            }
        }
    }
}