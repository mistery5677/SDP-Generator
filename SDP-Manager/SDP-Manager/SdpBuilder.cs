using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace SDP_Manager
{
    public static class Validation
    {
        public static bool IsIPv4(string s)
        {
            IPAddress ip;
            return !string.IsNullOrWhiteSpace(s)
                && s.Split('.').Length == 4
                && IPAddress.TryParse(s, out ip)
                && ip.AddressFamily == AddressFamily.InterNetwork;
        }

        public static bool IsMulticastIPv4(string s)
        {
            if (!IsIPv4(s)) return false;
            int first = int.Parse(s.Split('.')[0]);
            return first >= 224 && first <= 239;
        }

        public static bool IsPort(string s)
        {
            int p;
            return int.TryParse(s, out p) && p >= 1 && p <= 65535;
        }

        public static bool IsGuid(string s)
        {
            Guid g;
            return Guid.TryParse(s, out g);
        }
    }

    public static class SdpBuilder
    {
        // Default ST 2110-20 video template (1080p25, 4:2:2 10 bit).
        // EDIT the generated sdp_template.sdp file to match the format your board really uses:
        // a mismatch in the fmtp line is the most common reason a receiver does not lock.
        const string DefaultTemplate =
            "v=0\r\n" +
            "o=- {{session_id}} {{session_version}} IN IP4 {{source_ip}}\r\n" +
            "s={{stream_name}}\r\n" +
            "t=0 0\r\n" +
            "m=video {{port}} RTP/AVP 96\r\n" +
            "c=IN IP4 {{multicast_ip}}/{{ttl}}\r\n" +
            "a=source-filter: incl IN IP4 {{multicast_ip}} {{source_ip}}\r\n" +
            "a=rtpmap:96 raw/90000\r\n" +
            "a=fmtp:96 sampling=YCbCr-4:2:2; width=1920; height=1080; exactframerate=25; depth=10; colorimetry=BT709; PM=2110GPM; SSN=ST2110-20:2017; TP=2110TPN;\r\n" +
            "a=mediaclk:direct=0\r\n" +
            "a=ts-refclk:ptp=IEEE1588-2008:{{ptp_clock}}\r\n";

        // Built-in ST 2110-40 ancillary template (matches DeckLink IP output flows).
        public const string AncillaryTemplate =
            "v=0\r\n" +
            "o=- {{session_id}} {{session_version}} IN IP4 {{source_ip}}\r\n" +
            "s={{stream_name}}\r\n" +
            "t=0 0\r\n" +
            "m=video {{port}} RTP/AVP 98\r\n" +
            "c=IN IP4 {{multicast_ip}}/{{ttl}}\r\n" +
            "a=source-filter: incl IN IP4 {{multicast_ip}} {{source_ip}}\r\n" +
            "a=rtpmap:98 smpte291/90000\r\n" +
            "a=fmtp:98 00000000\r\n" +
            "a=ts-refclk:ptp=IEEE1588-2008:{{ptp_clock}}\r\n" +
            "a=mediaclk:direct=0\r\n";

        // Built-in ST 2110-30 audio template (matches DeckLink IP output flows).
        public const string AudioTemplate =
            "v=0\r\n" +
            "o=- {{session_id}} {{session_version}} IN IP4 {{source_ip}}\r\n" +
            "s={{stream_name}}\r\n" +
            "t=0 0\r\n" +
            "m=audio {{port}} RTP/AVP 97\r\n" +
            "c=IN IP4 {{multicast_ip}}/{{ttl}}\r\n" +
            "a=source-filter: incl IN IP4 {{multicast_ip}} {{source_ip}}\r\n" +
            "a=rtpmap:97 L24/48000/16\r\n" +
            "a=ptime:0.125\r\n" +
            "a=ts-refclk:ptp=IEEE1588-2008:{{ptp_clock}}\r\n" +
            "a=mediaclk:direct=0\r\n";

        /// <summary>Reads the template file; creates it with the default content if it does not exist.</summary>
        public static string LoadTemplate(string path)
        {
            if (!File.Exists(path))
            {
                File.WriteAllText(path, DefaultTemplate);
                Console.WriteLine("Template not found. Created a default one at: " + Path.GetFullPath(path));
                Console.WriteLine("Edit it to match your video format if needed.");
            }
            return File.ReadAllText(path);
        }

        /// <summary>
        /// Receiver native mode: audio/ancillary flows must use their own SDP essence
        /// format, not the video template file. Video keeps using the editable file.
        /// </summary>
        public static string LoadReceiverTemplate(int rawFlowType, string videoTemplatePath)
        {
            switch (rawFlowType)
            {
                case 1: // audio
                    Console.WriteLine("Using built-in ST 2110-30 audio SDP template.");
                    return AudioTemplate;
                case 2: // ancillary
                    Console.WriteLine("Using built-in ST 2110-40 ancillary SDP template.");
                    return AncillaryTemplate;
                default: // video
                    return LoadTemplate(videoTemplatePath);
            }
        }

        /// <summary>Replaces every {{key}} and fails if any placeholder is left.</summary>
        public static string Fill(string template, Dictionary<string, string> values)
        {
            string result = template;
            foreach (KeyValuePair<string, string> kv in values)
                result = result.Replace("{{" + kv.Key + "}}", kv.Value);

            MatchCollection left = Regex.Matches(result, @"\{\{[^}]*\}\}");
            if (left.Count > 0)
            {
                var names = new List<string>();
                foreach (Match m in left) names.Add(m.Value);
                throw new InvalidOperationException("Template has unfilled placeholders: " + string.Join(", ", names));
            }

            // SDP lines must end with CRLF
            string[] lines = result.Replace("\r\n", "\n").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join("\r\n", lines) + "\r\n";
        }
    }
}
