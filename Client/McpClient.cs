using Dignus.Collections;
using System.Diagnostics;
using System.Net.Http;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MCP.Core.Client
{
    public class McpClient : IAsyncDisposable
    {
        private readonly ProcessStartInfo _startInfo;
        private readonly Uri _address;
        private readonly Func<HttpRequestMessage, HttpCompletionOption, CancellationToken, Task<HttpResponseMessage>> _sendHttpAsync;
        private Process _process;
        private Task _standardError = Task.CompletedTask;
        private string _sessionId = "";
        private string _protocolVersion = "";
        private int _requestId;
        private int _busy;
        private bool _initialized;
        private bool _supportsTools;
        private bool _disposed;
        private bool _cancelled;

        public McpClient(ProcessStartInfo startInfo)
        {
            ArgumentNullException.ThrowIfNull(startInfo);
            _startInfo = startInfo;
        }

        public McpClient(Uri address, Func<HttpRequestMessage, HttpCompletionOption, CancellationToken, Task<HttpResponseMessage>> sendHttpAsync)
        {
            ArgumentNullException.ThrowIfNull(address);
            ArgumentNullException.ThrowIfNull(sendHttpAsync);
            if (address.IsAbsoluteUri == false)
            {
                throw new ArgumentException("The MCP endpoint must be an absolute URI.", nameof(address));
            }
            if (address.Scheme != Uri.UriSchemeHttps)
            {
                if (address.Scheme != Uri.UriSchemeHttp)
                {
                    throw new ArgumentException("Invalid MCP endpoint scheme.", nameof(address));
                }
            }
            if (address.UserInfo.Length > 0)
            {
                throw new ArgumentException("Unexpected credentials in the MCP address.", nameof(address));
            }
            _address = address;
            _sendHttpAsync = sendHttpAsync;
        }

        public async Task InitializeAsync(string clientName, string clientVersion, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(clientName);
            ArgumentException.ThrowIfNullOrWhiteSpace(clientVersion);
            EnterOperation(cancellationToken);
            try
            {
                if (_requestId != 0)
                {
                    throw new InvalidOperationException("The MCP client has already started.");
                }
                if (_startInfo != null)
                {
                    _startInfo.UseShellExecute = false;
                    _startInfo.CreateNoWindow = true;
                    _startInfo.RedirectStandardInput = true;
                    _startInfo.RedirectStandardOutput = true;
                    _startInfo.RedirectStandardError = true;
                    _startInfo.StandardInputEncoding = new UTF8Encoding(false);
                    _startInfo.StandardOutputEncoding = Encoding.UTF8;
                    _process = Process.Start(_startInfo) ?? throw new IOException("The MCP server could not be started.");
                    _standardError = Task.Factory.StartNew(DiscardStandardError, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
                JsonObject parameters = new()
                {
                    ["protocolVersion"] = McpProtocol.LegacyVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject
                    {
                        ["name"] = clientName,
                        ["version"] = clientVersion
                    }
                };
                JsonElement initialization = await SendAsync("initialize", ++_requestId, parameters, cancellationToken).ConfigureAwait(false);
                string version = initialization.GetProperty("protocolVersion").GetString();
                bool supported = McpProtocol.IsLegacyVersion(version);
                if (_process != null)
                {
                    if (version == "2024-11-05")
                    {
                        supported = true;
                    }
                }
                if (supported == false)
                {
                    throw new InvalidDataException("Unsupported MCP protocol version.");
                }
                _protocolVersion = version;
                await SendAsync("notifications/initialized", 0, null, cancellationToken).ConfigureAwait(false);
                _supportsTools = initialization.GetProperty("capabilities").TryGetProperty("tools", out _);
                _initialized = true;
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }

        public async Task<JsonObject> ListToolsAsync(CancellationToken cancellationToken)
        {
            EnterOperation(cancellationToken);
            try
            {
                RequireInitialization();
                JsonObject tools = new();
                if (_supportsTools == false)
                {
                    return tools;
                }
                UniqueSet<string> cursors = new(StringComparer.Ordinal);
                string cursor = "";
                do
                {
                    JsonObject page = new();
                    if (cursor.Length > 0)
                    {
                        page["cursor"] = cursor;
                    }
                    JsonElement result = await SendAsync("tools/list", ++_requestId, page, cancellationToken).ConfigureAwait(false);
                    foreach (JsonElement tool in result.GetProperty("tools").EnumerateArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string name = tool.GetProperty("name").GetString();
                        if (string.IsNullOrWhiteSpace(name) == true)
                        {
                            throw new InvalidDataException("Missing MCP tool name.");
                        }
                        tools.Add(name, JsonObject.Create(tool));
                    }
                    cursor = "";
                    if (result.TryGetProperty("nextCursor", out JsonElement nextCursor) == true)
                    {
                        cursor = nextCursor.GetString() ?? "";
                        if (cursors.Add(cursor) == false)
                        {
                            throw new InvalidDataException("Repeated MCP tool list cursor.");
                        }
                    }
                }
                while (cursor.Length > 0);
                return tools;
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }

        public async Task<JsonElement> CallToolAsync(string toolName, JsonObject arguments, CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
            ArgumentNullException.ThrowIfNull(arguments);
            EnterOperation(cancellationToken);
            try
            {
                RequireInitialization();
                if (_supportsTools == false)
                {
                    throw new InvalidOperationException("The MCP server did not advertise tools.");
                }
                JsonObject parameters = new()
                {
                    ["name"] = toolName,
                    ["arguments"] = arguments.DeepClone()
                };
                return await SendAsync("tools/call", ++_requestId, parameters, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }

        private void EnterOperation(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_cancelled == true)
            {
                throw new InvalidOperationException("The MCP session was cancelled.");
            }
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                throw new InvalidOperationException("Another operation is in progress on this MCP session.");
            }
        }

        private void RequireInitialization()
        {
            if (_initialized == false)
            {
                throw new InvalidOperationException("Initialize the MCP client before requesting tools.");
            }
        }

        private void AddSessionHeaders(HttpRequestMessage request)
        {
            if (_sessionId.Length > 0)
            {
                request.Headers.Add("Mcp-Session-Id", _sessionId);
            }
            if (_protocolVersion.Length > 0)
            {
                request.Headers.Add("MCP-Protocol-Version", _protocolVersion);
            }
        }

        private async Task<JsonElement> SendAsync(string method, int requestId, JsonObject parameters, CancellationToken cancellationToken)
        {
            JsonObject message = new()
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method
            };
            if (requestId > 0)
            {
                message["id"] = requestId;
            }
            if (parameters != null)
            {
                message["params"] = parameters;
            }
            try
            {
                return await ExchangeAsync(message, requestId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _cancelled = true;
                throw;
            }
        }

        private async Task<JsonElement> ExchangeAsync(JsonObject message, int requestId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_process != null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
                Stream input = _process.StandardInput.BaseStream;
                await input.WriteAsync(bytes, cancellationToken).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                await input.FlushAsync(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (requestId == 0)
                {
                    return default;
                }
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string line = await Task.Factory.StartNew(ReadStandardOutputLine, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(cancellationToken).ConfigureAwait(false);
                    if (line == null)
                    {
                        throw new EndOfStreamException("The MCP server closed its output.");
                    }
                    JsonElement result = await ReadMessageAsync(JsonElement.Parse(line), requestId, cancellationToken).ConfigureAwait(false);
                    if (result.ValueKind == JsonValueKind.Object)
                    {
                        return result;
                    }
                }
            }
            using HttpRequestMessage request = new(HttpMethod.Post, _address)
            {
                Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            AddSessionHeaders(request);
            using HttpResponseMessage response = await _sendHttpAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (requestId == 0)
            {
                return default;
            }
            if (requestId == 1)
            {
                if (response.Headers.TryGetValues("Mcp-Session-Id", out IEnumerable<string> values) == true)
                {
                    _sessionId = values.Single();
                }
            }
            using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            string mediaType = response.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
            {
                await foreach (SseItem<string> item in SseParser.Create(stream).EnumerateAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(item.Data) == true)
                    {
                        continue;
                    }
                    JsonElement result = await ReadMessageAsync(JsonElement.Parse(item.Data), requestId, cancellationToken).ConfigureAwait(false);
                    if (result.ValueKind == JsonValueKind.Object)
                    {
                        return result;
                    }
                }
            }
            else if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) == true)
            {
                using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                JsonElement result = await ReadMessageAsync(document.RootElement, requestId, cancellationToken).ConfigureAwait(false);
                if (result.ValueKind == JsonValueKind.Object)
                {
                    return result.Clone();
                }
            }
            throw new InvalidDataException("Missing MCP response.");
        }

        private void DiscardStandardError()
        {
            _process.StandardError.BaseStream.CopyTo(Stream.Null);
        }

        private string ReadStandardOutputLine()
        {
            return _process.StandardOutput.ReadLine();
        }

        private async Task<JsonElement> ReadMessageAsync(JsonElement message, int requestId, CancellationToken cancellationToken)
        {
            if (message.GetProperty("jsonrpc").GetString() != "2.0")
            {
                throw new InvalidDataException("Invalid MCP message.");
            }
            if (message.TryGetProperty("id", out JsonElement identifier) == false)
            {
                return default;
            }
            if (message.TryGetProperty("method", out JsonElement method) == true)
            {
                JsonObject reply = new()
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = JsonValue.Create(identifier)
                };
                if (method.GetString() == "ping")
                {
                    reply["result"] = new JsonObject();
                }
                else
                {
                    reply["error"] = new JsonObject
                    {
                        ["code"] = -32601,
                        ["message"] = "Method not found"
                    };
                }
                await ExchangeAsync(reply, 0, cancellationToken).ConfigureAwait(false);
                return default;
            }
            if (identifier.ValueKind != JsonValueKind.Number)
            {
                return default;
            }
            if (identifier.TryGetInt32(out int responseId) == false)
            {
                return default;
            }
            if (responseId != requestId)
            {
                return default;
            }
            if (message.TryGetProperty("error", out JsonElement error) == true)
            {
                int code = error.GetProperty("code").GetInt32();
                throw new InvalidDataException($"The MCP server returned JSON-RPC error {code}.");
            }
            JsonElement result = message.GetProperty("result");
            if (result.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("Invalid MCP result.");
            }
            return result;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed == true)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                throw new InvalidOperationException("Wait for the active MCP operation to finish before disposal.");
            }
            _disposed = true;
            if (_process != null)
            {
                using (_process)
                using (_process.StandardInput.BaseStream)
                using (_process.StandardOutput)
                using (_process.StandardError)
                {
                    await StopProcessAsync().ConfigureAwait(false);
                }
            }
            if (_sessionId.Length > 0)
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(1));
                using HttpRequestMessage request = new(HttpMethod.Delete, _address);
                try
                {
                    AddSessionHeaders(request);
                    using HttpResponseMessage response = await _sendHttpAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException)
                {
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }
            GC.SuppressFinalize(this);
        }

        private async Task StopProcessAsync()
        {
            if (_cancelled == false)
            {
                using CancellationTokenSource gracePeriod = new(TimeSpan.FromMilliseconds(500));
                try
                {
                    _process.StandardInput.BaseStream.Close();
                    await _process.WaitForExitAsync(gracePeriod.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
            }
            if (_process.HasExited == false)
            {
                try
                {
                    _process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (_process.HasExited == true)
                {
                }
                using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(2));
                await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            try
            {
                await _standardError.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
            catch (IOException)
            {
            }
        }
    }
}
