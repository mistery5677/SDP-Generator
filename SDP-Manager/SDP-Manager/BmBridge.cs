// .NET Framework 4.8 / C# 7.3 version. Build the project as x64 (Platform target = x64, "Prefer 32-bit" off).
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace SdpManager.Decklink
{
    public enum BmResult
    {
        Ok = 0, Fail = -1, NoDevice = -2, NoIp = -3, NoFlow = -4,
        Buffer = -5, Mismatch = -6, Arg = -7
    }

    public class BmException : Exception
    {
        public BmResult Result { get; private set; }

        public BmException(string op, int rc)
            : base(op + " failed: " + (BmResult)rc + " (" + rc + ")")
        {
            Result = (BmResult)rc;
        }
    }

    public class DeviceInfo
    {
        public int Index { get; private set; }
        public string Name { get; private set; }
        public bool HasIpExtensions { get; private set; }

        public DeviceInfo(int index, string name, bool hasIpExtensions)
        {
            Index = index;
            Name = name;
            HasIpExtensions = hasIpExtensions;
        }

        public override string ToString()
        {
            return Index + ": " + Name + " (IP/2110: " + HasIpExtensions + ")";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FlowInfo
    {
        public long Id;
        public int RawType;       // 0 = video, 1 = audio, 2 = ancillary (BMDIPFlowType)
        public int RawDirection;  // 0 = output/sender, 1 = input/receiver (BMDIPFlowDirection)

        public string TypeName
        {
            get
            {
                switch (RawType)
                {
                    case 0: return "video";
                    case 1: return "audio";
                    case 2: return "ancillary";
                    default: return "type " + RawType;
                }
            }
        }

        public string DirectionName
        {
            get
            {
                switch (RawDirection)
                {
                    case 0: return "output (sender)";
                    case 1: return "input (receiver)";
                    default: return "direction " + RawDirection;
                }
            }
        }

        public override string ToString()
        {
            return "flow " + Id + " - " + TypeName + ", " + DirectionName;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct NativeDeviceInfo
    {
        public int Index;
        public int HasIp;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
        public byte[] Name;
    }

    internal static class Native
    {
        const string Dll = "Decklink-API"; // Decklink-API.dll next to the exe, x64 build

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_init();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void bm_shutdown();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_list_devices([Out] NativeDeviceInfo[] devices, int max, out int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_open(int index, out IntPtr handle);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern void bm_close(IntPtr handle);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_device_name(IntPtr h, byte[] buf, int len, out int needed);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_list_flows(IntPtr h, [Out] FlowInfo[] flows, int max, out int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_get_sender_sdp(IntPtr h, long flowId, byte[] buf, int len, out int needed);
        // The SDP is passed as a null-terminated UTF-8 byte array (LPUTF8Str does not exist in .NET Framework).
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_set_receiver_sdp(IntPtr h, long flowId, byte[] sdpUtf8);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_get_receiver_sdp(IntPtr h, long flowId, byte[] buf, int len, out int needed);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_set_flow_output_address(IntPtr h, long flowId, ulong connector, byte[] addressUtf8);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_get_flow_output_address(IntPtr h, long flowId, ulong connector, byte[] buf, int len, out int needed);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] public static extern int bm_enable_flow(IntPtr h, long flowId, int enable);
    }

    public sealed class DecklinkDevice : IDisposable
    {
        IntPtr decklinkDevice;

        DecklinkDevice(IntPtr h) { decklinkDevice = h; }

        public static void Init()
        {
            int rc = Native.bm_init();
            if (rc != 0) throw new BmException("bm_init", rc);
        }

        public static void Shutdown() { Native.bm_shutdown(); }

        /// <summary>Lists all DeckLink devices. Call Init() first. The Index can be passed to Open().</summary>
        public static IReadOnlyList<DeviceInfo> ListDevices()
        {
            NativeDeviceInfo[] listDeviceInfo = new NativeDeviceInfo[32];
            // Arrays inside the struct must be allocated before the call
            for (int i = 0; i < listDeviceInfo.Length; i++) listDeviceInfo[i].Name = new byte[128];

            int count;
            int rc = Native.bm_list_devices(listDeviceInfo, listDeviceInfo.Length, out count);
            if (rc != 0) throw new BmException("bm_list_devices", rc);

            var list = new List<DeviceInfo>(count);
            for (int curDevice = 0; curDevice < count; curDevice++)
            {
                int n = Array.IndexOf(listDeviceInfo[curDevice].Name, (byte)0);
                string name = Encoding.UTF8.GetString(listDeviceInfo[curDevice].Name, 0, n < 0 ? 128 : n);
                list.Add(new DeviceInfo(listDeviceInfo[curDevice].Index, name, listDeviceInfo[curDevice].HasIp != 0));
            }
            return list;
        }

        public static DecklinkDevice Open(int index)
        {
            IntPtr bmdPointer;
            int rc = Native.bm_open(index, out bmdPointer);
            if (rc != 0) throw new BmException("bm_open", rc);
            return new DecklinkDevice(bmdPointer);
        }

        public string Name
        {
            get
            {
                return ReadString(delegate (byte[] b, int l, int[] n)
                {
                    return Native.bm_device_name(decklinkDevice, b, l, out n[0]);
                }, "bm_device_name");
            }
        }

        public IReadOnlyList<FlowInfo> ListFlows()
        {
            FlowInfo[] flowList = new FlowInfo[64];
            int count;
            int rc = Native.bm_list_flows(decklinkDevice, flowList, flowList.Length, out count);
            if (rc != 0) throw new BmException("bm_list_flows", rc);
            var list = new List<FlowInfo>(count);
            for (int curFlow = 0; curFlow < count; curFlow++) list.Add(flowList[curFlow]);
            return list;
        }

        /// <summary>Output (sender) flow: the SDP the card offers.</summary>
        public string GetSenderSdp(long flowId)
        {
            return ReadString(delegate (byte[] b, int l, int[] n)
            {
                return Native.bm_get_sender_sdp(decklinkDevice, flowId, b, l, out n[0]);
            }, "bm_get_sender_sdp");
        }

        /// <summary>Input (receiver) flow: writes the peer SDP and verifies it by reading it back.</summary>
        public void SetReceiverSdp(long flowId, string sdp)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(sdp + "\0"); // null terminator for the C side
            int rc = Native.bm_set_receiver_sdp(decklinkDevice, flowId, bytes);
            if (rc != 0) throw new BmException("bm_set_receiver_sdp", rc);
        }

        /// <summary>Input (receiver) flow: reads the currently configured peer SDP.</summary>
        public string GetReceiverSdp(long flowId)
        {
            return ReadString(delegate (byte[] b, int l, int[] n)
            {
                return Native.bm_get_receiver_sdp(decklinkDevice, flowId, b, l, out n[0]);
            }, "bm_get_receiver_sdp");
        }

        /// <summary>Output (sender) flow: sets the destination address ("ip:port") and verifies it by reading it back.</summary>
        public void SetFlowOutputAddress(long flowId, string address, ulong connector = 0)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(address + "\0"); // null terminator for the C side
            int rc = Native.bm_set_flow_output_address(decklinkDevice, flowId, connector, bytes);
            if (rc != 0) throw new BmException("bm_set_flow_output_address", rc);
        }

        /// <summary>Output (sender) flow: reads the currently configured destination address.</summary>
        public string GetFlowOutputAddress(long flowId, ulong connector = 0)
        {
            return ReadString(delegate (byte[] b, int l, int[] n)
            {
                return Native.bm_get_flow_output_address(decklinkDevice, flowId, connector, b, l, out n[0]);
            }, "bm_get_flow_output_address");
        }

        public void EnableFlow(long flowId, bool enable)
        {
            int rc = Native.bm_enable_flow(decklinkDevice, flowId, enable ? 1 : 0);
            if (rc != 0) throw new BmException("bm_enable_flow", rc);
        }

        // Two-pass read: first with a default buffer, retry with the size the DLL asks for.
        delegate int Reader(byte[] buf, int len, int[] needed);

        static string ReadString(Reader call, string op)
        {
            var buf = new byte[4096];
            var needed = new int[1];
            int rc = call(buf, buf.Length, needed);
            if (rc == (int)BmResult.Buffer)
            {
                buf = new byte[needed[0]];
                rc = call(buf, buf.Length, needed);
            }
            if (rc != 0) throw new BmException(op, rc);
            int n = Array.IndexOf(buf, (byte)0);
            return Encoding.UTF8.GetString(buf, 0, n < 0 ? buf.Length : n);
        }

        public void Dispose()
        {
            if (decklinkDevice != IntPtr.Zero) { Native.bm_close(decklinkDevice); decklinkDevice = IntPtr.Zero; }
        }
    }
}
