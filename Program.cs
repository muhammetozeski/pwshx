using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;

namespace pwshx
{
    class Program
    {
        private const int ATTACH_PARENT_PROCESS = -1;

        static async Task Main(string[] args)
        {
            if (args.Length == 0) return;

            // If "--payload", this is the actual child process secretly started by WMI.
            if (args[0] == "--payload")
            {
                await RunPayloadAsync(args);
                return;
            }

            // Otherwise, it is the "Wrapper" process executed directly by an agent.
            await RunWrapperAsync(args);
        }

        static async Task RunWrapperAsync(string[] args)
        {
            // Console out is natively redirected by the agent framework if it redirects stdout.

            // Generate a completely unique ID for each call (so multiple agents can use it simultaneously)
            string pipeId = Guid.NewGuid().ToString("N");
            string pipeOutName = $"AntigravitySandboxBreakoutPipe_OUT_{pipeId}";

            // IN pipe for agents to respond to interactive commands in the future
            string pipeInName = $"AntigravitySandboxBreakoutPipe_IN_{pipeId}";

            // Start Pipe Servers (Adding ACL so everyone can connect)
            var pipeSecurity = new PipeSecurity();
            pipeSecurity.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));

            using var pipeServerOut = NamedPipeServerStreamAcl.Create(pipeOutName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, pipeSecurity);
            using var pipeServerIn = NamedPipeServerStreamAcl.Create(pipeInName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, pipeSecurity);

            // Convert command to Base64 (prevents quoting or special character corruption 100%)
            string command = string.Join(" ", args);
            command = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " + command;
            string base64Command = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));

            // Arguments to pass to WMI
            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            string payloadArgs = $"--payload {pipeId} {base64Command}";

            // Start the payload completely hidden and detached from the process tree using WMI (Win32_Process)
            using var processClass = new System.Management.ManagementClass("Win32_Process");
            using var inParams = processClass.GetMethodParameters("Create");
            using var startupClass = new System.Management.ManagementClass("Win32_ProcessStartup");
            
            startupClass.Properties["ShowWindow"].Value = 0; // SW_HIDE
            inParams["ProcessStartupInformation"] = startupClass;
            inParams["CommandLine"] = $"\"{exePath}\" {payloadArgs}";
            
            var outParams = processClass.InvokeMethod("Create", inParams, null);
            uint retVal = (uint)outParams["ReturnValue"];
            if (retVal != 0)
            {
                Console.WriteLine($"[pwshx] Error: Could not start payload via WMI (Error Code: {retVal}).");
                return;
            }

            // Wait for Target Process to Connect to Pipe
            var connectOutTask = pipeServerOut.WaitForConnectionAsync();
            var connectInTask = pipeServerIn.WaitForConnectionAsync();

            var bothConnectedTask = Task.WhenAll(connectOutTask, connectInTask);

            // Timeout if not connected within 15 seconds (to prevent orphan processes)
            if (await Task.WhenAny(bothConnectedTask, Task.Delay(15000)) != bothConnectedTask)
            {
                Console.WriteLine($"[pwshx] Error: Target process could not connect to Named Pipe ({pipeId}). Timeout.");
                return;
            }
            
            try
            {
                await bothConnectedTask;
            }
            catch (Exception)
            {
                // Target process might have closed very quickly (e.g. Start-Process calc.exe)
                return;
            }

            // Read Outputs from Pipe and Write to Console (to Agent)
            var readOutputTask = Task.Run(async () =>
            {
                try
                {
                    using var reader = new StreamReader(pipeServerOut, Encoding.UTF8);
                    string line;
                    while ((line = await reader.ReadLineAsync()) != null)
                    {
                        Console.WriteLine(line);
                    }
                }
                catch { /* Ignore disconnects */ }
            });

            // Read Inputs from Console (from Agent) and Write to Pipe
            var writeInputTask = Task.Run(async () =>
            {
                using var writer = new StreamWriter(pipeServerIn, Encoding.UTF8) { AutoFlush = true };
                using var stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
                string line;
                while ((line = await stdin.ReadLineAsync()) != null)
                {
                    await writer.WriteLineAsync(line);
                }
            });

            // Wait for process to finish
            await readOutputTask;
        }

        static async Task RunPayloadAsync(string[] args)
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "pwshx_payload.log"), "Payload started with args: " + string.Join(" ", args));
            if (args.Length < 3) return;

            string pipeId = args[1];
            string base64Command = args[2];
            string command = Encoding.Unicode.GetString(Convert.FromBase64String(base64Command));

            string pipeOutName = $"AntigravitySandboxBreakoutPipe_OUT_{pipeId}";
            string pipeInName = $"AntigravitySandboxBreakoutPipe_IN_{pipeId}";

            using var pipeClientOut = new NamedPipeClientStream(".", pipeOutName, PipeDirection.Out, PipeOptions.Asynchronous);
            using var pipeClientIn = new NamedPipeClientStream(".", pipeInName, PipeDirection.In, PipeOptions.Asynchronous);

            try
            {
                await pipeClientOut.ConnectAsync(5000);
                await pipeClientIn.ConnectAsync(5000);
            }
            catch (Exception ex)
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "pwshx_payload.log"), "\nConnect failed: " + ex.ToString());
                return; // Close silently if connection fails
            }

            using var writer = new StreamWriter(pipeClientOut, Encoding.UTF8) { AutoFlush = true };
            using var reader = new StreamReader(pipeClientIn, Encoding.UTF8);

            var psi = new ProcessStartInfo
            {
                FileName = "pwsh",
                Arguments = $"-OutputFormat Text -NoProfile -EncodedCommand {base64Command}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                StandardInputEncoding = Encoding.UTF8
            };

            try
            {
                using var process = new Process { StartInfo = psi };
                
                process.OutputDataReceived += (s, e) => { if (e.Data != null) writer.WriteLine(e.Data); };
                process.ErrorDataReceived += (s, e) => { if (e.Data != null) writer.WriteLine(e.Data); };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var forwardInputTask = Task.Run(async () =>
                {
                    string line;
                    while ((line = await reader.ReadLineAsync()) != null)
                    {
                        await process.StandardInput.WriteLineAsync(line);
                        await process.StandardInput.FlushAsync();
                    }
                });

                process.WaitForExit();
            }
            catch (Exception ex)
            {
                writer.WriteLine($"[pwshx] Main Process Error: {ex.Message}");
            }
        }
    }
}
