using System.Data;
using AIToolbox.Web.Data;
using Microsoft.Data.SqlClient;

namespace AIToolbox.Web.Docs;

/// <summary>
/// A thin helper over the app's connection factory for the Document Q&amp;A repositories: parameterized commands only,
/// one connection per call (or per transaction), no state between calls.
/// </summary>
public sealed class DocsDb(SqlConnectionFactory connections)
{
    public static SqlParameter P(string name, object? value) => new(name, value ?? DBNull.Value);

    public static SqlParameter Text(string name, string? value) =>
        new(name, SqlDbType.NVarChar, -1) { Value = (object?)value ?? DBNull.Value };

    public Task<SqlConnection> OpenAsync(CancellationToken ct) => connections.OpenConnectionAsync(ct);

    public async Task<int> ExecuteAsync(string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using var connection = await OpenAsync(ct);
        return await ExecuteAsync(connection, null, sql, ct, parameters);
    }

    public static async Task<int> ExecuteAsync(SqlConnection connection, SqlTransaction? transaction, string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 120 };
        command.Parameters.AddRange(parameters);
        return await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<T?> ScalarAsync<T>(string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using var connection = await OpenAsync(ct);
        return await ScalarAsync<T>(connection, null, sql, ct, parameters);
    }

    public static async Task<T?> ScalarAsync<T>(SqlConnection connection, SqlTransaction? transaction, string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 120 };
        command.Parameters.AddRange(parameters);
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? default : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    public async Task<List<T>> QueryAsync<T>(string sql, Func<SqlDataReader, T> map, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<T>();
        while (await reader.ReadAsync(ct)) list.Add(map(reader));
        return list;
    }

    public async Task<T?> QuerySingleAsync<T>(string sql, Func<SqlDataReader, T> map, CancellationToken ct, params SqlParameter[] parameters) where T : class =>
        (await QueryAsync(sql, map, ct, parameters)).FirstOrDefault();
}

internal static class DocsReader
{
    public static string Str(this SqlDataReader r, string name) => r[name] is string s ? s : string.Empty;
    public static string? StrN(this SqlDataReader r, string name) => r[name] as string;
    public static int Int(this SqlDataReader r, string name) => Convert.ToInt32(r[name]);
    public static int? IntN(this SqlDataReader r, string name) => r[name] is DBNull ? null : Convert.ToInt32(r[name]);
    public static long Long(this SqlDataReader r, string name) => Convert.ToInt64(r[name]);
    public static long? LongN(this SqlDataReader r, string name) => r[name] is DBNull ? null : Convert.ToInt64(r[name]);
    public static bool Bool(this SqlDataReader r, string name) => r[name] is bool b && b;
    public static decimal Dec(this SqlDataReader r, string name) => r[name] is DBNull ? 0m : Convert.ToDecimal(r[name]);
    public static decimal? DecN(this SqlDataReader r, string name) => r[name] is DBNull ? null : Convert.ToDecimal(r[name]);
    public static DateTime? DateN(this SqlDataReader r, string name) => r[name] is DBNull ? null : DateTime.SpecifyKind((DateTime)r[name], DateTimeKind.Utc);
    public static DateTime Date(this SqlDataReader r, string name) => DateTime.SpecifyKind((DateTime)r[name], DateTimeKind.Utc);
    public static Guid? GuidN(this SqlDataReader r, string name) => r[name] is DBNull ? null : (Guid)r[name];
    public static short? ShortN(this SqlDataReader r, string name) => r[name] is DBNull ? null : Convert.ToInt16(r[name]);
}
