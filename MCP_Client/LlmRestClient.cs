using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace MCP_Client
{
    public class LlmRestClient : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly string _apiKey;
        private readonly string _model;

        /// <summary>
        /// Creates a lightweight REST client for an LLM API that talks directly
        /// to the provider endpoint with an API key.
        /// </summary>
        public LlmRestClient(string apiKey, string model = "gemini-3.5-flash-lite")
        {
            _apiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey));
            _model = model;
            _httpClient = new HttpClient();
        }

        /// <summary>
        /// Sends a chat conversation to the LLM and returns the raw JSON response.
        /// Optionally accepts a list of function declarations so the model can
        /// request tool calls in its reply.
        /// </summary>
        public async Task<string> GenerateContentAsync(List<Dictionary<string, object>> messages, List<FunctionDeclaration> tools = null)
        {
            string url = $"https://generativelanguage.googleapis.com/v1beta/models/{_model}:generateContent?key={_apiKey}";

            var payload = new Dictionary<string, object>
            {
                { "contents", messages }
            };

            if (tools != null && tools.Count > 0)
            {
                payload["tools"] = new[]
                {
                    new Dictionary<string, object>
                    {
                        { "functionDeclarations", tools }
                    }
                };
            }

            var jsonOptions = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = false
            };

            string jsonPayload = JsonSerializer.Serialize(payload, jsonOptions);
            var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

            var response = await _httpClient.PostAsync(url, content);
            string responseString = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                throw new Exception($"LLM API error ({response.StatusCode}): {responseString}");
            }

            return responseString;
        }

        /// <summary>
        /// Disposes the underlying HttpClient.
        /// </summary>
        public void Dispose()
        {
            _httpClient?.Dispose();
        }
    }

    public class FunctionDeclaration
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public object Parameters { get; set; } = new object();
    }
}