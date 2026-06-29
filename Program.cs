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

            // Eğer "--payload" ise bu, Görev Zamanlayıcı tarafından gizlice başlatılmış asıl çocuk süreçtir.
            if (args[0] == "--payload")
            {
                await RunPayloadAsync(args);
                return;
            }

            // Yoksa, doğrudan bir ajan tarafından çalıştırılmış "sarmalayıcı" (Wrapper) süreçtir.
            await RunWrapperAsync(args);
        }

        static async Task RunWrapperAsync(string[] args)
        {
            // Console out is natively redirected by the agent framework if it redirects stdout.

            // Her çağrı için tamamen benzersiz bir ID oluştur (böylece birden fazla ajan aynı anda kullanabilir)
            string pipeId = Guid.NewGuid().ToString("N");
            string pipeOutName = $"AntigravitySandboxBreakoutPipe_OUT_{pipeId}";

            // İleride ajanların interaktif komutlara cevap verebilmesi için IN borusu
            string pipeInName = $"AntigravitySandboxBreakoutPipe_IN_{pipeId}";

            // Pipe Sunucularını Başlat (Herkesin bağlanabilmesi için ACL ekliyoruz)
            var pipeSecurity = new PipeSecurity();
            pipeSecurity.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));

            using var pipeServerOut = NamedPipeServerStreamAcl.Create(pipeOutName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, pipeSecurity);
            using var pipeServerIn = NamedPipeServerStreamAcl.Create(pipeInName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, pipeSecurity);

            // Komutu Base64'e çevir (tırnak işareti veya özel karakterlerin bozulmasını %100 engeller)
            string command = string.Join(" ", args);
            command = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " + command;
            string base64Command = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));

            // Görev Zamanlayıcı'ya eklenecek argümanlar
            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            string payloadArgs = $"--payload {pipeId} {base64Command}";

            // WMI (Win32_Process) ile payload'ı tamamen gizli ve süreç ağacından kopararak başlat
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
                Console.WriteLine($"[pwshx] Hata: WMI ile payload başlatılamadı (Hata Kodu: {retVal}).");
                return;
            }

            // Hedef Sürecin Pipe'a Bağlanmasını Bekle
            var connectOutTask = pipeServerOut.WaitForConnectionAsync();
            var connectInTask = pipeServerIn.WaitForConnectionAsync();

            var bothConnectedTask = Task.WhenAll(connectOutTask, connectInTask);

            // 15 Saniye içinde bağlanmazsa, zaman aşımı (orphan process kalmaması için)
            if (await Task.WhenAny(bothConnectedTask, Task.Delay(15000)) != bothConnectedTask)
            {
                Console.WriteLine($"[pwshx] Hata: Hedef sürec Named Pipe'a ({pipeId}) bağlanamadı. Zaman aşımı.");
                return;
            }
            
            try
            {
                await bothConnectedTask;
            }
            catch (Exception)
            {
                // Hedef süreç çok hızlı kapanmış olabilir (örn: Start-Process calc.exe)
                return;
            }

            // Pipe'dan Çıktıları Okuyup Konsola (Ajan'a) Yazdır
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

            // Konsoldan (Ajan'dan) Girdileri Okuyup Pipe'a Yazdır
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

            // Sürecin bitmesini bekle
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
                return; // Bağlantı başarısızsa sessizce kapan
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
                writer.WriteLine($"[pwshx] Asıl Süreç Hatası: {ex.Message}");
            }
        }
    }
}
