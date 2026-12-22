#define NETFRAMEWORK
using System;
using System.Diagnostics;
using System.Net;

namespace SDP_Manager
{
    public static class Helper
    {
        public const int TimeoutSeconds = 2;

        public static bool TestConnection(string sourceIp, string targetIp)
        {
            if (IPAddress.TryParse(sourceIp, out _) == false
                || IPAddress.TryParse(targetIp, out _) == false)
            {
                return false;
            }

#if NETFRAMEWORK || NETSTANDARD2_0
            const bool isWindows = true;
#else
            bool isWindows = OperatingSystem.IsWindows();
#endif

            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = "ping",
                Arguments = isWindows
                    ? $"-n 1 -w {TimeoutSeconds * 1000} {targetIp}"
                    : $"-S {sourceIp} -c 1 -W {TimeoutSeconds} {targetIp}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using (Process process = Process.Start(psi))
            {
                if (process == null)    
                {
                    return false;
                }

                if (process.WaitForExit((TimeoutSeconds + 1) * 1000) == false)
                {
                    try { process.Kill(); } catch { }
                    return false;
                }

                return process.ExitCode == 0;
            }
        }

    }
}
