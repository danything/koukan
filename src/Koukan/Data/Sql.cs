using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Koukan.Data;

/// <summary>
/// SQL を流して、行を型に移す小さな道具 (5ym/noren の Data/Sql.cs を小さくしたもの)。Dapper と同じ名前と使い方にしてある。
///
/// 引数は匿名型のプロパティを @名前 で渡す。行は列の名前と同じ名前のプロパティに入れる。INTEGER の 0/1 は bool にも入る。
/// Native AOT でトリムされても動くように、反射で読む型は型引数で受ける (DynamicallyAccessedMembers)。
/// 行の型を書く Query・ExecuteScalar は型引数を 2 つは推論できないので、引数を <see cref="Args{T}"/> で包む
/// </summary>
public static class Sql
{
    const DynamicallyAccessedMemberTypes ArgMembers = DynamicallyAccessedMemberTypes.PublicProperties;
    const DynamicallyAccessedMemberTypes RowMembers = DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicParameterlessConstructor;

    static class PropsOf<[DynamicallyAccessedMembers(ArgMembers)] T>
    {
        public static readonly PropertyInfo[] All = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance);
    }

    /// <summary>SQL の引数 (匿名型の値と、そのプロパティ)。<see cref="Args{T}"/> で作る</summary>
    public readonly record struct SqlArgs(object Value, PropertyInfo[] Props);

    public static SqlArgs Args<[DynamicallyAccessedMembers(ArgMembers)] T>(T value) where T : notnull => new(value, PropsOf<T>.All);

    static SqliteCommand Command(SqliteConnection c, string sql, SqlArgs? args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        if (args is { } a)
            foreach (var p in a.Props)
                cmd.Parameters.AddWithValue($"@{p.Name}", p.GetValue(a.Value) ?? DBNull.Value);
        return cmd;
    }

    public static int Execute(this SqliteConnection c, string sql)
    {
        using var cmd = Command(c, sql, null);
        return cmd.ExecuteNonQuery();
    }

    public static int Execute<[DynamicallyAccessedMembers(ArgMembers)] TArgs>(this SqliteConnection c, string sql, TArgs args) where TArgs : notnull
    {
        using var cmd = Command(c, sql, Args(args));
        return cmd.ExecuteNonQuery();
    }

    public static T ExecuteScalar<T>(this SqliteConnection c, string sql, SqlArgs? args = null)
    {
        using var cmd = Command(c, sql, args);
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? default! : (T)To(value, typeof(T));
    }

    public static List<T> Query<[DynamicallyAccessedMembers(RowMembers)] T>(this SqliteConnection c, string sql, SqlArgs? args = null) where T : new()
    {
        using var cmd = Command(c, sql, args);
        using var reader = cmd.ExecuteReader();
        var props = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var columns = Enumerable.Range(0, reader.FieldCount).Select(i => props.GetValueOrDefault(reader.GetName(i))).ToArray();
        var rows = new List<T>();
        while (reader.Read())
        {
            var row = new T();
            for (var i = 0; i < columns.Length; i++)
            {
                // NULL は作ったときの既定値 (null・0・false) のまま
                if (columns[i] is not { } p || reader.IsDBNull(i)) continue;
                p.SetValue(row, To(reader.GetValue(i), p.PropertyType));
            }
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>SQLite の値 (long・double・string・byte[]) を、入れる先の型に合わせる。</summary>
    static object To(object value, Type type)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (target.IsInstanceOfType(value)) return value;
        if (target == typeof(bool)) return Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0;
        return Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
    }
}
