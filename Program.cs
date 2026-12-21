using System.Data;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

// ---------------- CONFIG ----------------
const string OllamaUrl = "http://localhost:11434";
const string Model = "llama3.2";   // or "qwen2.5-coder", "sqlcoder", "mistral" ...
// Use a READ-ONLY SQL login for safety!
const string ConnectionString =
    "Server=localhost;Database=EmployeeDb;User Id=sa;Password=123456;TrustServerCertificate=True;";
// ----------------------------------------

var http = new HttpClient { BaseAddress = new Uri(OllamaUrl), Timeout = TimeSpan.FromMinutes(5) };

Console.WriteLine("Loading database schema...");
string schema = await LoadSchemaAsync(ConnectionString);

Console.WriteLine("Ready. Ask questions about your data (type 'exit' to quit).\n");

while (true)
{
    Console.Write("Question> ");
    var question = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(question) || question.Trim().ToLower() == "exit") break;

    try
    {
        // 1) LLM: question -> SQL
        string sql = await GenerateSqlAsync(http, schema, question);
        Console.ForegroundColor = ConsoleColor.DarkCyan;
        Console.WriteLine($"\nGenerated SQL:\n{sql}\n");
        Console.ResetColor();

        // 2) Safety check
        if (!IsSafeSelect(sql))
        {
            Console.WriteLine("Rejected: only a single read-only SELECT is allowed.\n");
            continue;
        }

        // 3) Run on SQL Server
        DataTable table = await ExecuteQueryAsync(ConnectionString, sql);
        PrintTable(table);

        // 4) LLM: results -> natural-language answer
        string answer = await SummarizeAsync(http, question, sql, table);
        Console.WriteLine($"\nAnswer: {answer}\n");
    }
    catch (Exception ex)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"Error: {ex.Message}\n");
        Console.ResetColor();
    }
}

// ============ SCHEMA ============
static async Task<string> LoadSchemaAsync(string connStr)
{
    const string q = @"
        SELECT c.TABLE_SCHEMA, c.TABLE_NAME, c.COLUMN_NAME, c.DATA_TYPE
        FROM INFORMATION_SCHEMA.COLUMNS c
        JOIN INFORMATION_SCHEMA.TABLES t
          ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME
        WHERE t.TABLE_TYPE = 'BASE TABLE'
        ORDER BY c.TABLE_SCHEMA, c.TABLE_NAME, c.ORDINAL_POSITION";

    var sb = new StringBuilder();
    await using var conn = new SqlConnection(connStr);
    await conn.OpenAsync();
    await using var cmd = new SqlCommand(q, conn);
    await using var r = await cmd.ExecuteReaderAsync();

    string? current = null;
    while (await r.ReadAsync())
    {
        string full = $"[{r.GetString(0)}].[{r.GetString(1)}]";
        if (full != current)
        {
            if (current != null) sb.AppendLine(")");
            sb.Append($"TABLE {full} (");
            current = full;
        }
        else sb.Append(", ");
        sb.Append($"{r.GetString(2)} {r.GetString(3)}");
    }
    if (current != null) sb.AppendLine(")");
    return sb.ToString();
}

// ============ OLLAMA ============
static async Task<string> CallOllamaAsync(HttpClient http, string system, string user, bool json = false)
{
    var body = new
    {
        model = Model,
        stream = false,
        options = new { temperature = 0 },
        messages = new[]
        {
            new { role = "system", content = system },
            new { role = "user",   content = user }
        }
    };

    var resp = await http.PostAsJsonAsync("/api/chat", body);
    resp.EnsureSuccessStatusCode();

    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
    return doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
}

static async Task<string> GenerateSqlAsync(HttpClient http, string schema, string question)
{
    string system = $@"You are an expert T-SQL (SQL Server) assistant.
Given the database schema below, write ONE read-only T-SQL SELECT query that answers the user's question.
Rules:
- Output ONLY the SQL query, no explanation, no markdown fences.
- Use only tables and columns that exist in the schema.
- Use TOP instead of LIMIT. Limit results to TOP 100 unless asked otherwise.
- Never use INSERT, UPDATE, DELETE, DROP, ALTER, EXEC, or any DDL.

SCHEMA:
{schema}";

    string raw = await CallOllamaAsync(http, system, question);
    return CleanSql(raw);
}

static async Task<string> SummarizeAsync(HttpClient http, string question, string sql, DataTable table)
{
    // Keep the payload small
    var rows = table.AsEnumerable().Take(50).Select(r =>
        table.Columns.Cast<DataColumn>().ToDictionary(c => c.ColumnName, c => r[c] is DBNull ? null : r[c]));
    string data = JsonSerializer.Serialize(rows);

    string system = "You answer questions about database query results. Be concise and accurate. Use only the data provided.";
    string user = $"Question: {question}\nSQL used: {sql}\nResult rows (JSON): {data}\n\nAnswer the question.";
    return await CallOllamaAsync(http, system, user);
}

// ============ SQL HELPERS ============
static string CleanSql(string raw)
{
    // Strip ```sql fences and any text around them
    var m = Regex.Match(raw, @"```(?:sql)?\s*(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase);
    string sql = m.Success ? m.Groups[1].Value : raw;
    return sql.Trim().TrimEnd(';').Trim();
}

static bool IsSafeSelect(string sql)
{
    if (!Regex.IsMatch(sql, @"^\s*(SELECT|WITH)\b", RegexOptions.IgnoreCase)) return false;
    if (sql.Contains(';')) return false; // block stacked statements
    if (sql.Contains("--") || sql.Contains("/*")) return false;

    string[] banned = { "INSERT", "UPDATE", "DELETE", "DROP", "ALTER", "CREATE", "TRUNCATE",
                        "EXEC", "EXECUTE", "MERGE", "GRANT", "REVOKE", "xp_", "sp_", "INTO" };
    return !banned.Any(b => Regex.IsMatch(sql, $@"\b{Regex.Escape(b)}", RegexOptions.IgnoreCase));
}

static async Task<DataTable> ExecuteQueryAsync(string connStr, string sql)
{
    await using var conn = new SqlConnection(connStr);
    await conn.OpenAsync();
    await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 };
    await using var reader = await cmd.ExecuteReaderAsync();
    var dt = new DataTable();
    dt.Load(reader);
    return dt;
}

static void PrintTable(DataTable dt)
{
    if (dt.Rows.Count == 0) { Console.WriteLine("(no rows)"); return; }

    Console.WriteLine(string.Join(" | ", dt.Columns.Cast<DataColumn>().Select(c => c.ColumnName)));
    Console.WriteLine(new string('-', 60));
    foreach (DataRow row in dt.Rows.Cast<DataRow>().Take(50))
        Console.WriteLine(string.Join(" | ", row.ItemArray.Select(v => v is DBNull ? "NULL" : v?.ToString())));
    if (dt.Rows.Count > 50) Console.WriteLine($"... ({dt.Rows.Count} rows total)");
}
