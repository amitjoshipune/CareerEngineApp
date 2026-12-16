using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Npgsql;

internal class Program02
{
    private const string DbConnectionString =
        "Host=localhost;Username=postgres;Password=postgres;Database=extract_demo_db";

    private static async Task Main02(string[] args)
    {
        string windowsMachineIp = "192.168.0.189";
        // IMPORTANT: Tool calling in Ollama requires /api/chat (not /api/generate)
        string ollamaChatUrl = $"http://{windowsMachineIp}:11434/api/chat";

        string incomingJdDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "ExtractDemo",
            "IncomingDocs");

        if (!Directory.Exists(incomingJdDir))
        {
            Directory.CreateDirectory(incomingJdDir);
            Console.WriteLine($"Created {incomingJdDir}. Drop .txt files there and run again.");
            return;
        }

        string[] targets = Directory.GetFiles(incomingJdDir, "*.txt");
        if (targets.Length == 0)
        {
            Console.WriteLine("No .txt files found.");
            return;
        }

        using var httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };

        // 1. Define the C# Tool Schema so Llama 3.2 knows what function it can call
        var toolsDefinition = new[]
        {
            new
            {
                type = "function",
                function = new
                {
                    name = "save_extract_to_postgres",
                    description = "Extracts title and skill lists and saves them into the PostgreSQL database.",
                    parameters = new
                    {
                        type = "object",
                        properties = new
                        {
                            JobTitle = new { type = "string", description = "The title of the document" },
                            CoreSkills = new { type = "array", items = new { type = "string" }, description = "Primary required skills" },
                            SecondarySkills = new { type = "array", items = new { type = "string" }, description = "Nice-to-have skills" },
                            ExperienceRange = new { type = "string", description = "Years of experience required, or Not Specified" }
                        },
                        required = new[] { "JobTitle", "CoreSkills", "SecondarySkills", "ExperienceRange" }
                    }
                }
            }
        };

        foreach (string file in targets)
        {
            Console.WriteLine($"Processing: {Path.GetFileName(file)}");
            string fileContents = await File.ReadAllTextAsync(file);
            if (string.IsNullOrWhiteSpace(fileContents)) continue;

            // 2. Build conversation history
            var messages = new List<object>
            {
                new
                {
                    role = "system",
                    content = "You are a document extract assistant. Extract the job details from the user's text and call the 'save_extract_to_postgres' tool to store them. Do not guess missing skills."
                },
                new
                {
                    role = "user",
                    content = fileContents
                }
            };

            var payload = new
            {
                model = "llama3.2",
                messages = messages,
                tools = toolsDefinition,
                stream = false,
                options = new { temperature = 0.1 }
            };

            // 3. Call Windows Ollama Machine
            using HttpResponseMessage response = await httpClient.PostAsJsonAsync(ollamaChatUrl, payload);
            response.EnsureSuccessStatusCode();

            string rawJson = await response.Content.ReadAsStringAsync();
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement messageElement = doc.RootElement.GetProperty("message");

            // 4. Check if Llama 3.2 decided to invoke a tool
            if (messageElement.TryGetProperty("tool_calls", out JsonElement toolCalls) &&
                toolCalls.GetArrayLength() > 0)
            {
                // Add the assistant's tool_call request back into conversation history
                messages.Add(JsonSerializer.Deserialize<object>(messageElement.GetRawText())!);

                foreach (JsonElement toolCall in toolCalls.EnumerateArray())
                {
                    JsonElement fn = toolCall.GetProperty("function");
                    string fnName = fn.GetProperty("name").GetString() ?? "";
                    JsonElement fnArgs = fn.GetProperty("arguments");

                    if (fnName == "save_extract_to_postgres")
                    {
                        Console.WriteLine($"[AI Tool Triggered] Executing {fnName}...");

                        // 5. Execute the actual local C# method on Ubuntu
                        string toolResult = await ExecuteSaveJobToolAsync(fnArgs, fileContents);
                        Console.WriteLine($"[Tool Output] {toolResult}");

                        // 6. Send tool result back to Llama 3.2 for final confirmation message
                        messages.Add(new
                        {
                            role = "tool",
                            content = toolResult
                        });
                    }
                }

                // 7. Second LLM call so the model can summarize what it just did
                var followUpPayload = new
                {
                    model = "llama3.2",
                    messages = messages,
                    stream = false
                };

                using HttpResponseMessage finalResponse = await httpClient.PostAsJsonAsync(ollamaChatUrl, followUpPayload);
                string finalJson = await finalResponse.Content.ReadAsStringAsync();
                using JsonDocument finalDoc = JsonDocument.Parse(finalJson);
                string finalReply = finalDoc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";

                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"[AI Final Summary]: {finalReply}\n");
                Console.ResetColor();
            }
            else
            {
                Console.WriteLine("Model responded without calling a tool:");
                Console.WriteLine(messageElement.GetProperty("content").GetString());
            }
        }
    }

    // Actual C# Tool Implementation (runs on your Ubuntu laptop)
    private static async Task<string> ExecuteSaveJobToolAsync(JsonElement args, string rawText)
    {
        string title = args.GetProperty("JobTitle").GetString() ?? "Unknown Title";
        string exp = args.GetProperty("ExperienceRange").GetString() ?? "Not Specified";

        var coreSkills = new List<string>();
        foreach (var item in args.GetProperty("CoreSkills").EnumerateArray())
            coreSkills.Add(item.GetString() ?? "");

        var secSkills = new List<string>();
        foreach (var item in args.GetProperty("SecondarySkills").EnumerateArray())
            secSkills.Add(item.GetString() ?? "");

        await using var conn = new NpgsqlConnection(DbConnectionString);
        await conn.OpenAsync();

        const string sql =
            """
            INSERT INTO extracted_docs (doc_title, core_skills, secondary_skills, experience_range, raw_text)
            VALUES (@title, @core, @sec, @exp, @raw);
            """;

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("title", title);
        cmd.Parameters.AddWithValue("core", coreSkills.ToArray());
        cmd.Parameters.AddWithValue("sec", secSkills.ToArray());
        cmd.Parameters.AddWithValue("exp", exp);
        cmd.Parameters.AddWithValue("raw", rawText);

        int rows = await cmd.ExecuteNonQueryAsync();
        return $"Success: Inserted '{title}' ({coreSkills.Count} core skills) into PostgreSQL. Rows affected: {rows}.";
    }
}
