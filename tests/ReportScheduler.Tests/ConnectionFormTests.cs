using Microsoft.Data.SqlClient;
using ReportScheduler.Services;

namespace ReportScheduler.Tests;

public class ConnectionFormTests
{
    private static ConnectionForm Form(Action<ConnectionForm>? tweak = null)
    {
        var f = new ConnectionForm { Server = "myserver.database.windows.net", Database = "SalesDb", AuthType = ConnectionFormMapper.Sql, UserName = "report_reader", Password = "p@ss;word=1" };
        tweak?.Invoke(f);
        return f;
    }

    [Fact]
    public void A_sql_login_becomes_a_connection_string_and_special_characters_in_the_password_are_safe()
    {
        var cs = ConnectionFormMapper.Build(Form());
        var b = new SqlConnectionStringBuilder(cs);
        Assert.Equal("myserver.database.windows.net", b.DataSource);
        Assert.Equal("SalesDb", b.InitialCatalog);
        Assert.Equal("report_reader", b.UserID);
        Assert.Equal("p@ss;word=1", b.Password);                // a ; or = in the password cannot inject another setting
        Assert.True(b.Encrypt); Assert.False(b.TrustServerCertificate); Assert.Equal(30, b.ConnectTimeout);
        ConnectionProtector.Validate(cs);
    }

    [Fact]
    public void A_port_is_added_to_the_server_but_not_twice()
    {
        Assert.Equal("prod01,1444", new SqlConnectionStringBuilder(ConnectionFormMapper.Build(Form(f => { f.Server = "prod01"; f.Port = 1444; }))).DataSource);
        Assert.Equal("prod01,1500", new SqlConnectionStringBuilder(ConnectionFormMapper.Build(Form(f => { f.Server = "prod01,1500"; f.Port = null; }))).DataSource);
    }

    [Theory]
    [InlineData(ConnectionFormMapper.Windows)]
    [InlineData(ConnectionFormMapper.EntraDefault)]
    [InlineData(ConnectionFormMapper.EntraManagedIdentity)]
    public void Methods_without_a_password_never_keep_one(string auth)
    {
        var existing = ConnectionFormMapper.Build(Form());      // a saved SQL login with a password
        var cs = ConnectionFormMapper.Build(Form(f => { f.AuthType = auth; f.UserName = null; f.Password = null; }), existing);
        var b = new SqlConnectionStringBuilder(cs);
        Assert.Equal("", b.Password); Assert.Equal("", b.UserID);
        Assert.Equal(auth == ConnectionFormMapper.Windows, b.IntegratedSecurity);
        Assert.Equal(auth switch
        {
            ConnectionFormMapper.EntraDefault => SqlAuthenticationMethod.ActiveDirectoryDefault,
            ConnectionFormMapper.EntraManagedIdentity => SqlAuthenticationMethod.ActiveDirectoryManagedIdentity,
            _ => SqlAuthenticationMethod.NotSpecified
        }, b.Authentication);
    }

    [Fact]
    public void Entra_password_sets_the_authentication_method()
    {
        var b = new SqlConnectionStringBuilder(ConnectionFormMapper.Build(Form(f => f.AuthType = ConnectionFormMapper.EntraPassword)));
        Assert.Equal(SqlAuthenticationMethod.ActiveDirectoryPassword, b.Authentication);
        Assert.Equal("report_reader", b.UserID); Assert.Equal("p@ss;word=1", b.Password);
    }

    [Fact]
    public void Editing_keeps_the_saved_password_when_the_box_is_empty_and_keeps_settings_the_form_does_not_show()
    {
        var existing = ConnectionFormMapper.Build(Form()) + ";MultipleActiveResultSets=True;ApplicationIntent=ReadOnly";
        var cs = ConnectionFormMapper.Build(Form(f => { f.Password = ""; f.Database = "OtherDb"; f.UserName = "new_user"; }), existing);
        var b = new SqlConnectionStringBuilder(cs);
        Assert.Equal("p@ss;word=1", b.Password);                 // unchanged
        Assert.Equal("new_user", b.UserID); Assert.Equal("OtherDb", b.InitialCatalog);
        Assert.True(b.MultipleActiveResultSets); Assert.Equal(ApplicationIntent.ReadOnly, b.ApplicationIntent);

        var changed = new SqlConnectionStringBuilder(ConnectionFormMapper.Build(Form(f => f.Password = "brand-new"), existing));
        Assert.Equal("brand-new", changed.Password);
    }

    [Fact]
    public void A_saved_connection_is_read_back_into_the_fields_without_the_password()
    {
        var f = ConnectionFormMapper.Parse("Server=tcp:prod01,1444;Database=Shop;User ID=reader;Password=secret;Encrypt=True;TrustServerCertificate=True;Connect Timeout=45");
        Assert.Equal("prod01", f.Server); Assert.Equal(1444, f.Port); Assert.Equal("Shop", f.Database);
        Assert.Equal(ConnectionFormMapper.Sql, f.AuthType); Assert.Equal("reader", f.UserName);
        Assert.True(f.Encrypt); Assert.True(f.TrustServerCertificate); Assert.Equal(45, f.TimeoutSeconds);
        Assert.Null(f.Password);

        Assert.Equal(ConnectionFormMapper.Windows, ConnectionFormMapper.Parse("Server=.\\SQL1;Database=x;Integrated Security=true").AuthType);
        Assert.Equal(ConnectionFormMapper.EntraManagedIdentity, ConnectionFormMapper.Parse("Server=s;Database=x;Authentication=Active Directory Managed Identity").AuthType);
        Assert.Equal(ConnectionFormMapper.EntraPassword, ConnectionFormMapper.Parse("Server=s;Database=x;Authentication=Active Directory Password;User ID=u;Password=p").AuthType);
        Assert.Equal("prod\\INST1", ConnectionFormMapper.Parse("Server=prod\\INST1;Database=x;User ID=u;Password=p").Server);
        Assert.True(ConnectionFormMapper.HasSavedPassword("Server=s;Database=x;User ID=u;Password=p"));
        Assert.False(ConnectionFormMapper.HasSavedPassword("Server=s;Database=x;Integrated Security=true"));
    }

    [Fact]
    public void Build_then_parse_round_trips()
    {
        var f = ConnectionFormMapper.Parse(ConnectionFormMapper.Build(Form(x => { x.Port = 1433; x.TrustServerCertificate = true; x.TimeoutSeconds = 60; })));
        Assert.Equal("myserver.database.windows.net", f.Server); Assert.Equal(1433, f.Port); Assert.Equal("SalesDb", f.Database);
        Assert.Equal("report_reader", f.UserName); Assert.True(f.TrustServerCertificate); Assert.Equal(60, f.TimeoutSeconds);
    }

    [Fact]
    public void Validation_reads_like_a_dialog()
    {
        Assert.Empty(ConnectionFormMapper.Validate(Form(), hasSavedPassword: false));
        var empty = ConnectionFormMapper.Validate(new ConnectionForm { AuthType = ConnectionFormMapper.Sql }, false).Select(e => e.Field).ToList();
        Assert.Contains("Server", empty); Assert.Contains("Database", empty); Assert.Contains("UserName", empty); Assert.Contains("Password", empty);

        Assert.Empty(ConnectionFormMapper.Validate(Form(f => f.Password = null), hasSavedPassword: true));                 // editing: keep the saved password
        Assert.Contains(ConnectionFormMapper.Validate(Form(f => f.Password = null), false), e => e.Field == "Password");
        Assert.Empty(ConnectionFormMapper.Validate(Form(f => { f.AuthType = ConnectionFormMapper.Windows; f.UserName = null; f.Password = null; }), false));

        Assert.Contains(ConnectionFormMapper.Validate(Form(f => f.Server = "Server=x;Password=y"), false), e => e.Field == "Server");     // a pasted connection string is refused
        Assert.Contains(ConnectionFormMapper.Validate(Form(f => f.Port = 70000), false), e => e.Field == "Port");
        Assert.Contains(ConnectionFormMapper.Validate(Form(f => { f.Server = "host,1433"; f.Port = 1433; }), false), e => e.Field == "Port");
        Assert.Contains(ConnectionFormMapper.Validate(Form(f => f.TimeoutSeconds = 1), false), e => e.Field == "TimeoutSeconds");
        Assert.Contains(ConnectionFormMapper.Validate(Form(f => f.AuthType = "Kerberos?"), false), e => e.Field == "AuthType");
    }
}
