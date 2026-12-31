using System.IO;
using System.IO.Pipes;
using System.Text;

namespace HypeBoost;

/// <summary>
/// Strictly opt-in local Named Pipe IPC client for cooperating with RyzenTuner.
/// Never connects or creates any pipe unless Settings.EnableRyzenTunerBridge is explicitly enabled.
/// Zero network sockets, zero kernel drivers, short non-blocking timeout (400 ms).
/// </summary>
public static class RyzenTunerBridgeService
{
    public const string DefaultPipeName = "HypeBoost_RyzenTuner_IPC_v1";
    public const int ProtocolVersion = 1;

    public static BridgeCommandResponse SendCommand(
        BridgeCommandRequest request,
        string pipeName = DefaultPipeName,
        int connectTimeoutMs = 400,
        int ioTimeoutMs = 1500)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Action))
        {
            return new BridgeCommandResponse
            {
                Success = false,
                Reachable = false,
                Message = "Richiesta IPC non valida."
            };
        }

        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            client.Connect(Math.Clamp(connectTimeoutMs, 100, 3000));

            using var cts = new CancellationTokenSource(Math.Clamp(ioTimeoutMs, 300, 5000));
            string payload = JsonHelper.Write(request).Replace("\r", "").Replace("\n", "");
            byte[] outBytes = Encoding.UTF8.GetBytes(payload + "\n");
            client.WriteAsync(outBytes, 0, outBytes.Length, cts.Token).GetAwaiter().GetResult();
            client.FlushAsync(cts.Token).GetAwaiter().GetResult();

            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 2048, leaveOpen: true);
            string? rawLine = reader.ReadLineAsync(cts.Token).GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(rawLine))
            {
                return new BridgeCommandResponse
                {
                    Success = false,
                    Reachable = true,
                    Message = "RyzenTuner ha chiuso il canale senza risposta."
                };
            }

            var resp = JsonHelper.Read<BridgeCommandResponse>(rawLine);
            if (resp == null)
            {
                return new BridgeCommandResponse
                {
                    Success = false,
                    Reachable = true,
                    Message = "Risposta IPC non leggibile da RyzenTuner."
                };
            }
            resp.Reachable = true;
            return resp;
        }
        catch (TimeoutException)
        {
            return new BridgeCommandResponse
            {
                Success = false,
                Reachable = false,
                Message = "RyzenTuner non raggiungibile (avvia RyzenTuner e attiva il Bridge IPC nelle sue Impostazioni)."
            };
        }
        catch (IOException)
        {
            return new BridgeCommandResponse
            {
                Success = false,
                Reachable = false,
                Message = "Canale IPC RyzenTuner non disponibile."
            };
        }
        catch (Exception ex)
        {
            return new BridgeCommandResponse
            {
                Success = false,
                Reachable = false,
                Message = $"Errore IPC RyzenTuner: {ex.Message}"
            };
        }
    }

    public static Task<BridgeCommandResponse> PingAsync(string pipeName = DefaultPipeName, int connectTimeoutMs = 400) =>
        Task.Run(() => SendCommand(new BridgeCommandRequest
        {
            ProtocolVersion = ProtocolVersion,
            Action = "PING",
            SourceApp = "HypeBoost",
            SourceVersion = Engine.CurrentVersion
        }, pipeName, connectTimeoutMs));

    public static BridgeCommandResponse NotifyEngageGaming(
        Settings settings,
        string? activeGameName,
        Action<string, string>? log = null,
        string pipeName = DefaultPipeName)
    {
        if (settings == null || !settings.EnableRyzenTunerBridge)
        {
            return new BridgeCommandResponse { Success = false, Reachable = false, Message = "Bridge IPC disattivato." };
        }

        var res = SendCommand(new BridgeCommandRequest
        {
            ProtocolVersion = ProtocolVersion,
            Action = "ENGAGE_GAMING",
            GameName = string.IsNullOrWhiteSpace(activeGameName) ? "Gaming Session" : activeGameName,
            EnableCpuProfile = settings.BridgeActivateCpuProfile,
            EnableGpuProfile = settings.BridgeActivateGpuProfile,
            SourceApp = "HypeBoost",
            SourceVersion = Engine.CurrentVersion
        }, pipeName);

        if (res.Success)
            log?.Invoke("ok", $"[RyzenTuner Bridge] {res.Message}");
        else
            log?.Invoke("info", $"[RyzenTuner Bridge] {res.Message}");

        return res;
    }

    public static BridgeCommandResponse NotifyDisengageGaming(
        Settings settings,
        Action<string, string>? log = null,
        string pipeName = DefaultPipeName)
    {
        if (settings == null || !settings.EnableRyzenTunerBridge)
        {
            return new BridgeCommandResponse { Success = false, Reachable = false, Message = "Bridge IPC disattivato." };
        }

        var res = SendCommand(new BridgeCommandRequest
        {
            ProtocolVersion = ProtocolVersion,
            Action = "DISENGAGE_GAMING",
            SourceApp = "HypeBoost",
            SourceVersion = Engine.CurrentVersion
        }, pipeName);

        if (res.Success)
            log?.Invoke("ok", $"[RyzenTuner Bridge] {res.Message}");
        else
            log?.Invoke("info", $"[RyzenTuner Bridge] {res.Message}");

        return res;
    }
}
