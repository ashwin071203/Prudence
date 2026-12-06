using Npgsql;
using Prudence.Api.Common;

namespace Prudence.Tests.Unit;

public class PostgresUrlTests
{
    [Fact]
    public void Url_is_converted_to_key_value_form()
    {
        var cs = PostgresUrl.ToConnectionString("postgresql://prudence:p%40ss%3Aword@dpg-abc.oregon-postgres.render.com:6543/prudence_db?sslmode=require");
        var b = new NpgsqlConnectionStringBuilder(cs);
        Assert.Equal("dpg-abc.oregon-postgres.render.com", b.Host);
        Assert.Equal(6543, b.Port);
        Assert.Equal("prudence_db", b.Database);
        Assert.Equal("prudence", b.Username);
        Assert.Equal("p@ss:word", b.Password);
        Assert.Equal(SslMode.Require, b.SslMode);
    }

    [Fact]
    public void Url_without_port_uses_the_default()
    {
        var b = new NpgsqlConnectionStringBuilder(PostgresUrl.ToConnectionString("postgres://u:p@dpg-internal/db"));
        Assert.Equal(5432, b.Port);
        Assert.Equal("dpg-internal", b.Host);
    }

    [Fact]
    public void Key_value_form_passes_through_unchanged()
    {
        const string cs = "Host=postgres;Port=5432;Database=prudence;Username=prudence;Password=x";
        Assert.Equal(cs, PostgresUrl.ToConnectionString(cs));
    }
}
