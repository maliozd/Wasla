using System.CommandLine;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wasla.Application.Abstractions.Security;
using Wasla.Cli;
using Wasla.Domain.Entities.Central;
using Wasla.Infrastructure.Persistence.Central;

namespace Wasla.UnitTests.Cli;

/// <summary>
/// WAS-137: the CLI registers, gates and documents exactly the approved command tree. Every command and option has one
/// name and no alias; <see cref="CliHelpPrinter"/> lets through and lists the same commands; and each tenant command and
/// option reaches its handler. Handlers run against an empty in-memory CentralDb and stop on validation, so no tenant
/// database is opened, created or dropped.
/// </summary>
[Collection(nameof(CliConsoleCollection))]
public sealed class CliCommandInventoryTests
{
    /// <summary>The approved tree: every registered command with its exact options.</summary>
    private static readonly IReadOnlyDictionary<string, string[]> ApprovedTree = new Dictionary<string, string[]>
    {
        ["add-tenant"] = ["--name", "--slug", "--domain", "--admin-email", "--admin-password", "--admin-name", "--sql-server", "--sql-auth", "--business-phone", "--city", "--country"],
        ["provision-signup-request"] = ["--registration-id", "--dry-run", "--force", "--sql-server", "--sql-auth"],
        ["create-pilot-invitation"] = ["--slug", "--business-name", "--owner-name", "--city", "--district", "--neighborhood", "--street-address", "--postal-code", "--address-note", "--plan", "--valid-days"],
        ["renew-pilot-invitation"] = ["--registration-id", "--valid-days"],
        ["add-central-admin"] = ["--email", "--password", "--display-name"],
        ["reset-central-admin-password"] = ["--email", "--password"],
        ["reset-password"] = ["--scope", "--email", "--tenant", "--dry-run"],
        ["list-central-admins"] = [],
        ["migrate-central"] = [],
        ["seed-turkey-reference-data"] = [],
        ["seed-address-reference-data"] = ["--source", "--dry-run", "--report"],
        ["migrate-tenant"] = ["--slug", "--tenant-id", "--include-inactive"],
        ["migrate-all-tenants"] = ["--dry-run", "--only"],
        ["migration-status"] = ["--require-current"],
        ["delete-tenant"] = ["--slug", "--tenant-id", "--confirm", "--force-production"],
        ["reset-tenant-db"] = ["--slug", "--tenant-id", "--confirm", "--force-production"],
        ["reset-all-tenant-dbs"] = ["--confirm", "--force-production"],
        ["seed-tenant-admin"] = ["--slug", "--admin-email", "--admin-password", "--admin-name"],
        ["update-tenant-profile"] = ["--tenant", "--business-phone", "--city", "--country"],
        ["adopt-yemeksepeti-connection"] = ["--slug", "--restaurant", "--apply"],
        ["list-tenants"] = [],
        ["encrypt"] = [],
        ["create-user"] = ["--tenant-slug", "--email", "--password", "--role", "--name"],
        ["generate-print-bridge-token"] = ["--tenant-id", "--slug", "--name"],
        ["seed-print-job"] = ["--slug", "--tenant-id"],
        ["list-print-jobs"] = ["--slug", "--tenant-id"],
        ["meal-webhook-registration"] =
        [
            "--name", "--token-file", "--stage", "--apply", "--enable", "--disable", "--new-secret", "--send-secret", "--refresh-token", "--print-request",
            "--test-order"
        ],
        ["meal-webhook-inbox"] = ["--limit", "--replay", "--slug"],
        ["pilot-applications-retention"] = ["--dry-run", "--batch-size"],
        ["count-order-customer-data"] = [],
    };

    /// <summary>Handled in Program.cs before the command tree is built, so they are known but not registered.</summary>
    private static readonly string[] HandledBeforeTheTree = ["help", "hash-password"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // --- Registered tree ----------------------------------------------------------------------------

    [Fact]
    public void TheRootCommand_RegistersExactlyTheApprovedCommands()
    {
        var root = CliCommandTree.Build(EmptyHost());

        Assert.Equal(
            ApprovedTree.Keys.Order(StringComparer.Ordinal),
            root.Subcommands.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Empty(root.Options);
        Assert.Empty(root.Arguments);
    }

    [Fact]
    public void EveryCommand_HasExactlyTheApprovedOptions_AndNoNestedCommands()
    {
        var root = CliCommandTree.Build(EmptyHost());

        foreach (var command in root.Subcommands)
        {
            Assert.Equal(
                ApprovedTree[command.Name].Order(StringComparer.Ordinal),
                command.Options.Select(o => Assert.Single(o.Aliases)).Order(StringComparer.Ordinal));
            Assert.Empty(command.Subcommands);
        }
    }

    [Fact]
    public void NoCommandOrOption_HasAnAlias()
    {
        var root = CliCommandTree.Build(EmptyHost());

        Assert.Equal([root.Name], root.Aliases);
        foreach (var command in root.Subcommands)
        {
            Assert.Equal([command.Name], command.Aliases);
            foreach (var option in command.Options)
                Assert.Equal(["--" + option.Name], option.Aliases);
        }
    }

    [Fact]
    public void OnlyEncrypt_TakesAnArgument()
    {
        var root = CliCommandTree.Build(EmptyHost());

        var withArguments = root.Subcommands.Where(c => c.Arguments.Count > 0).ToList();

        var encrypt = Assert.Single(withArguments);
        Assert.Equal("encrypt", encrypt.Name);
        Assert.Equal("plaintext", Assert.Single(encrypt.Arguments).Name);
    }

    [Fact]
    public void TheRootDescription_NamesWasla()
    {
        var root = CliCommandTree.Build(EmptyHost());

        Assert.StartsWith("Wasla CLI", root.Description, StringComparison.Ordinal);
    }

    // --- Known-command gate -------------------------------------------------------------------------

    [Fact]
    public void TheKnownCommandGate_MatchesTheRegisteredCommands()
    {
        var registered = CliCommandTree.Build(EmptyHost()).Subcommands.Select(c => c.Name);

        Assert.Equal(
            registered.Concat(HandledBeforeTheTree).Order(StringComparer.Ordinal),
            CliHelpPrinter.KnownCommands.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheKnownCommandGate_LetsTheRegisteredCreateUserCommandThrough()
    {
        var root = CliCommandTree.Build(EmptyHost());

        Assert.Single(root.Subcommands, c => c.Name == "create-user");
        Assert.True(CliHelpPrinter.IsKnownCommand("create-user"));
    }

    // --- Help text ----------------------------------------------------------------------------------

    [Fact]
    public async Task GeneralHelp_HasTheWaslaHeader_AndListsExactlyTheKnownCommands()
    {
        var output = await CaptureAsync(() => { CliHelpPrinter.PrintGeneralHelp(); return Task.FromResult(0); });

        var lines = output.Output.Split(Environment.NewLine);
        Assert.Equal("Wasla CLI", lines[0]);
        Assert.Contains("Tenant commands:", lines);

        Assert.Equal(
            CliHelpPrinter.KnownCommands.Order(StringComparer.Ordinal),
            ListedCommands(lines).Order(StringComparer.Ordinal));
        AssertMentionsOnlyKnownCommandsAndRegisteredOptions(output.Output);
    }

    [Fact]
    public async Task CommandHelp_StartsWithTheCommand_AndMentionsOnlyKnownCommandsAndRegisteredOptions()
    {
        foreach (var command in CliHelpPrinter.KnownCommands)
        {
            var output = await CaptureAsync(() => { CliHelpPrinter.PrintCommandHelp(command); return Task.FromResult(0); });

            Assert.StartsWith(command, output.Output, StringComparison.Ordinal);
            AssertMentionsOnlyKnownCommandsAndRegisteredOptions(output.Output);
        }
    }

    [Theory]
    [InlineData("add-tenant", "add-tenant --name <name> --slug <slug>")]
    [InlineData("update-tenant-profile", "update-tenant-profile --tenant <slug-or-id>")]
    [InlineData("delete-tenant", "delete-tenant --tenant-id <guid> --confirm")]
    [InlineData("reset-tenant-db", "reset-tenant-db --tenant-id <guid> --confirm")]
    [InlineData("reset-all-tenant-dbs", "reset-all-tenant-dbs --confirm")]
    [InlineData("migrate-all-tenants", "-- migrate-all-tenants")]
    [InlineData("create-user", "create-user --tenant-slug <slug> --email <email> --password <password> --role <role> [--name <full name>]")]
    public async Task CommandHelp_ShowsTheTenantCommandUsage(string command, string expected)
    {
        var output = await CaptureAsync(() => { CliHelpPrinter.PrintCommandHelp(command); return Task.FromResult(0); });

        Assert.Contains(expected, output.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateUserHelp_SaysWhoRunsIt_TheRolesAndPasswordRules_AndUsesAFakeExample()
    {
        var output = (await CaptureAsync(() => { CliHelpPrinter.PrintCommandHelp("create-user"); return Task.FromResult(0); })).Output;

        Assert.Contains("A local administrative command for", output, StringComparison.Ordinal);
        Assert.Contains("it needs ENCRYPTION_MASTER_KEY and access to CentralDb and the tenant", output, StringComparison.Ordinal);
        Assert.Contains("Tenant Owners add users on the Web panel's Users page (/settings/users) instead.", output, StringComparison.Ordinal);
        Assert.Contains("--role is one of: Owner, Manager, Kitchen, Cashier, Viewer (by name).", output, StringComparison.Ordinal);
        Assert.Contains("--password must have at least 8 characters.", output, StringComparison.Ordinal);
        Assert.Contains("--password is visible in shell history and in the process list", output, StringComparison.Ordinal);
        Assert.Contains("-- create-user --tenant-slug demo --email kitchen@example.com --password \"Fake-password-1\" --role Kitchen", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeneralHelp_ListsCreateUser_UnderAccountCommands()
    {
        var lines = (await CaptureAsync(() => { CliHelpPrinter.PrintGeneralHelp(); return Task.FromResult(0); })).Output
            .Split(Environment.NewLine);

        var account = Array.IndexOf(lines, "Account commands:");
        var next = Array.FindIndex(lines, account + 1, line => line.EndsWith(" commands:", StringComparison.Ordinal));
        Assert.True(account >= 0 && next > account);
        Assert.Contains(
            "  create-user               Add a user with a role to an existing active tenant.",
            lines[account..next]);
    }

    // --- Parser routing -----------------------------------------------------------------------------

    public static TheoryData<string[], string, string, string> TenantCommandLines => new()
    {
        { ["migrate-tenant", "--tenant-id", "11111111-1111-1111-1111-111111111111"], "migrate-tenant", "--tenant-id", "11111111-1111-1111-1111-111111111111" },
        { ["migrate-tenant", "--slug", "demo"], "migrate-tenant", "--slug", "demo" },
        { ["migrate-all-tenants", "--only", "demo", "--only", "other"], "migrate-all-tenants", "--only", "demo,other" },
        { ["delete-tenant", "--tenant-id", "11111111-1111-1111-1111-111111111111", "--confirm"], "delete-tenant", "--tenant-id", "11111111-1111-1111-1111-111111111111" },
        { ["reset-tenant-db", "--tenant-id", "11111111-1111-1111-1111-111111111111", "--confirm", "--force-production"], "reset-tenant-db", "--tenant-id", "11111111-1111-1111-1111-111111111111" },
        { ["reset-all-tenant-dbs", "--confirm"], "reset-all-tenant-dbs", "--confirm", "True" },
        { ["add-tenant", "--name", "Demo", "--slug", "demo", "--domain", "demo.wasla.local", "--admin-email", "owner@demo.test", "--admin-password", "Fake-password-1"], "add-tenant", "--slug", "demo" },
        { ["list-tenants"], "list-tenants", "", "" },
        { ["seed-tenant-admin", "--slug", "demo", "--admin-email", "owner@demo.test", "--admin-password", "Fake-password-1"], "seed-tenant-admin", "--slug", "demo" },
        { ["update-tenant-profile", "--tenant", "demo", "--city", "Istanbul"], "update-tenant-profile", "--tenant", "demo" },
        { ["generate-print-bridge-token", "--tenant-id", "11111111-1111-1111-1111-111111111111"], "generate-print-bridge-token", "--tenant-id", "11111111-1111-1111-1111-111111111111" },
        { ["seed-print-job", "--tenant-id", "11111111-1111-1111-1111-111111111111"], "seed-print-job", "--tenant-id", "11111111-1111-1111-1111-111111111111" },
        { ["list-print-jobs", "--tenant-id", "11111111-1111-1111-1111-111111111111"], "list-print-jobs", "--tenant-id", "11111111-1111-1111-1111-111111111111" },
        { ["create-user", "--tenant-slug", "demo", "--email", "user@demo.test", "--password", "Fake-password-1", "--role", "Viewer"], "create-user", "--tenant-slug", "demo" },
    };

    [Theory]
    [MemberData(nameof(TenantCommandLines))]
    public void TenantCommandLines_ParseToTheirCommand_WithTheTenantOptionValue(string[] args, string command, string option, string value)
    {
        var root = CliCommandTree.Build(EmptyHost());

        var result = root.Parse(args);

        Assert.Empty(result.Errors);
        Assert.Equal(command, result.CommandResult.Command.Name);
        if (option.Length == 0)
            return;

        var parsed = result.GetValueForOption(Assert.Single(result.CommandResult.Command.Options, o => o.Aliases.Contains(option)));
        Assert.Equal(value, parsed is string[] values ? string.Join(",", values) : Convert.ToString(parsed));
    }

    /// <summary>WAS-214: a dry run or a report without a catalog source is refused before CentralDb is touched.</summary>
    [Theory]
    [InlineData("--dry-run")]
    [InlineData("--report", "catalog.json")]
    public async Task SeedAddressReferenceData_WithoutASource_RefusesADryRunOrAReport(params string[] options)
    {
        var root = CliCommandTree.Build(EmptyHost());

        var (code, output) = await CaptureAsync(() => root.InvokeAsync(["seed-address-reference-data", .. options]));

        Assert.Equal(2, code);
        Assert.Contains("--dry-run and --report need --source", output, StringComparison.Ordinal);
    }

    [Fact]
    public void SeedAddressReferenceData_ParsesTheCatalogOptions()
    {
        var root = CliCommandTree.Build(EmptyHost());

        var result = root.Parse(["seed-address-reference-data", "--source", "/srv/turkey-geo-api/data/jsonl", "--dry-run", "--report", "dry-run.json"]);

        Assert.Empty(result.Errors);
        var options = result.CommandResult.Command.Options.ToDictionary(o => Assert.Single(o.Aliases), StringComparer.Ordinal);
        Assert.Equal("/srv/turkey-geo-api/data/jsonl", result.GetValueForOption(options["--source"]));
        Assert.Equal(true, result.GetValueForOption(options["--dry-run"]));
        Assert.Equal("dry-run.json", result.GetValueForOption(options["--report"]));
    }

    [Fact]
    public void CreateUser_ParsesEveryOption()
    {
        var root = CliCommandTree.Build(EmptyHost());

        var result = root.Parse(["create-user", "--tenant-slug", "demo", "--email", "kitchen@example.com", "--password", "Fake-password-1", "--role", "Kitchen", "--name", "Demo Kitchen"]);

        Assert.Empty(result.Errors);
        var options = result.CommandResult.Command.Options.ToDictionary(o => Assert.Single(o.Aliases), StringComparer.Ordinal);
        Assert.Equal("demo", result.GetValueForOption(options["--tenant-slug"]));
        Assert.Equal("kitchen@example.com", result.GetValueForOption(options["--email"]));
        Assert.Equal("Fake-password-1", result.GetValueForOption(options["--password"]));
        Assert.Equal("Kitchen", result.GetValueForOption(options["--role"]));
        Assert.Equal("Demo Kitchen", result.GetValueForOption(options["--name"]));
    }

    [Theory]
    [InlineData("--tenant-slug")]
    [InlineData("--email")]
    [InlineData("--password")]
    [InlineData("--role")]
    public async Task CreateUser_WithoutARequiredOption_IsRefusedByTheParser_BeforeItsHandler(string missing)
    {
        string[] full = ["create-user", "--tenant-slug", "demo", "--email", "kitchen@example.com", "--password", "Fake-password-1", "--role", "Kitchen"];
        var index = Array.IndexOf(full, missing);
        var args = full.Where((_, i) => i != index && i != index + 1).ToArray();

        var parsed = CliCommandTree.Build(EmptyHost()).Parse(args);
        Assert.Contains(parsed.Errors, e => e.Message == $"Option '{missing}' is required.");

        // The handler, had it run, would end with "No user was created." or a validation message and exit code 2.
        using var host = EmptyHost();
        var (code, output) = await CaptureAsync(() => CliCommandTree.Build(host).InvokeAsync(args));

        Assert.Equal(1, code);
        Assert.Contains($"Option '{missing}' is required.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("No user was created.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Fake-password-1", output, StringComparison.Ordinal);
    }

    public static TheoryData<string[], int, string> TenantCommandHandlers => new()
    {
        { ["migrate-tenant"], 2, "Specify --slug or --tenant-id." },
        { ["migrate-tenant", "--tenant-id", "not-a-guid"], 2, "--tenant-id must be a valid GUID." },
        { ["migrate-tenant", "--slug", "demo", "--tenant-id", "11111111-1111-1111-1111-111111111111"], 2, "Use either --slug or --tenant-id, not both." },
        { ["migrate-all-tenants", "--only", "unknown-tenant"], 2, "Tenant slug not found: unknown-tenant" },
        { ["list-tenants"], 0, "| Slug" },
        { ["add-tenant", "--name", "Demo", "--slug", "not a slug", "--domain", "demo.wasla.local", "--admin-email", "owner@demo.test", "--admin-password", "Fake-password-1"], 2, "Slug must match" },
        { ["seed-tenant-admin", "--slug", "not a slug", "--admin-email", "owner@demo.test", "--admin-password", "Fake-password-1"], 2, "Slug must match" },
        { ["update-tenant-profile", "--tenant", "unknown-tenant", "--city", "Istanbul"], 2, "Tenant not found." },
        { ["generate-print-bridge-token", "--tenant-id", "11111111-1111-1111-1111-111111111111"], 2, "Tenant not found or inactive." },
        { ["generate-print-bridge-token"], 2, "Usage: generate-print-bridge-token --tenant-id <guid> | --slug <slug>" },
        { ["seed-print-job", "--tenant-id", "not-a-guid"], 2, "--tenant-id must be a valid GUID." },
        { ["list-print-jobs"], 2, "Specify --slug or --tenant-id." },
        { ["create-user", "--tenant-slug", "not a slug", "--email", "user@demo.test", "--password", "Fake-password-1", "--role", "Viewer"], 2, "Tenant slug must match" },
        { ["create-user", "--tenant-slug", "demo", "--email", "not-an-email", "--password", "Fake-password-1", "--role", "Viewer"], 2, "Email must be a valid email address." },
        { ["create-user", "--tenant-slug", "demo", "--email", "user@demo.test", "--password", "Fake-password-1", "--role", "Owner,Manager"], 2, "Role must be one of: Owner, Manager, Kitchen, Cashier, Viewer." },
        { ["create-user", "--tenant-slug", "demo", "--email", "user@demo.test", "--password", "Fake-1!", "--role", "Viewer"], 2, "Password must be at least 8 characters." },
        { ["create-user", "--tenant-slug", "unknown-tenant", "--email", "user@demo.test", "--password", "Fake-password-1", "--role", "Viewer"], 2, "Tenant not found for slug." },
    };

    [Theory]
    [MemberData(nameof(TenantCommandHandlers))]
    public async Task TenantCommands_ReachTheirHandlerValidation(string[] args, int expectedExitCode, string expectedOutput)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        using var host = CentralOnlyHost(connection);
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<CentralDbContext>().Database.EnsureCreatedAsync(Ct);

        var (code, output) = await CaptureAsync(() => CliCommandTree.Build(host).InvokeAsync(args));

        Assert.Equal(expectedExitCode, code);
        Assert.Contains(expectedOutput, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MigrationStatus_RequireCurrent_RejectsPendingCentralMigrations()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        using var host = CentralOnlyHost(connection);
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<CentralDbContext>().Database.EnsureCreatedAsync(Ct);

        var (code, output) = await CaptureAsync(() => CliCommandTree.Build(host).InvokeAsync(["migration-status", "--require-current"]));

        Assert.Equal(1, code);
        Assert.Contains("Migration readiness check failed.", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 1)]
    public async Task MigrationStatus_RequireCurrent_RejectsUnknownHistoryAndUnreadableActiveTenant(
        bool unknownHistory, bool unreadableTenant, int expectedCode)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(Ct);
        using var host = CentralOnlyHost(connection);
        using (var scope = host.Services.CreateScope())
        {
            var central = scope.ServiceProvider.GetRequiredService<CentralDbContext>();
            await central.Database.EnsureCreatedAsync(Ct);
            await central.Database.ExecuteSqlRawAsync(
                "CREATE TABLE \"__EFMigrationsHistory\" (\"MigrationId\" TEXT NOT NULL PRIMARY KEY, \"ProductVersion\" TEXT NOT NULL);");
            foreach (var migration in central.Database.GetMigrations())
                await central.Database.ExecuteSqlRawAsync(
                    "INSERT INTO \"__EFMigrationsHistory\" VALUES ({0}, '8.0.10');", migration);
            if (unknownHistory)
                await central.Database.ExecuteSqlRawAsync(
                    "INSERT INTO \"__EFMigrationsHistory\" VALUES ('20990101_NewerBuild', '8.0.10');");
            if (unreadableTenant)
            {
                central.Tenants.Add(new Tenant
                {
                    Name = "Unreachable", Slug = "unreachable", PrimaryDomain = "unreachable.app.wasla.local",
                    DatabaseName = "Wasla_Unreachable", EncryptedConnectionString = "fake"
                });
                await central.SaveChangesAsync(Ct);
            }
        }

        var (code, output) = await CaptureAsync(() => CliCommandTree.Build(host).InvokeAsync(["migration-status", "--require-current"]));

        Assert.Equal(expectedCode, code);
        Assert.Contains(expectedCode == 0 ? "All active databases are current" : "Migration readiness check failed", output, StringComparison.Ordinal);
        if (unreadableTenant)
            Assert.Contains("(could not read migration status) InvalidOperationException", output, StringComparison.Ordinal);
    }

    // --- Destructive guards -------------------------------------------------------------------------

    [Theory]
    [InlineData("delete-tenant", "--slug", "demo")]
    [InlineData("delete-tenant", "--tenant-id", "11111111-1111-1111-1111-111111111111")]
    [InlineData("reset-tenant-db", "--slug", "demo")]
    [InlineData("reset-tenant-db", "--tenant-id", "11111111-1111-1111-1111-111111111111")]
    [InlineData("reset-all-tenant-dbs")]
    [InlineData("reset-all-tenant-dbs", "--force-production")]
    public async Task DestructiveTenantCommands_WithoutConfirm_AreRefusedBeforeAnyDatabaseAccess(params string[] args)
    {
        // A host without services: any database access would throw instead of returning the refusal.
        using var host = EmptyHost();

        var (code, output) = await CaptureAsync(() => CliCommandTree.Build(host).InvokeAsync(args));

        Assert.Equal(2, code);
        Assert.Contains("Refusing to run destructive command without --confirm.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("About to", output, StringComparison.Ordinal);
    }

    // --- Helpers ------------------------------------------------------------------------------------

    private static IEnumerable<string> ListedCommands(IEnumerable<string> lines)
    {
        var inSection = false;
        foreach (var line in lines)
        {
            if (line.EndsWith(" commands:", StringComparison.Ordinal))
            {
                inSection = true;
                continue;
            }

            if (line == "Examples:")
                yield break;

            if (inSection && line.StartsWith("  ", StringComparison.Ordinal) && line.Length > 2 && line[2] != ' ')
                yield return line[2..].Split(' ')[0];
        }
    }

    private static void AssertMentionsOnlyKnownCommandsAndRegisteredOptions(string output)
    {
        var registeredOptions = CliCommandTree.Build(EmptyHost()).Subcommands
            .SelectMany(c => c.Options)
            .SelectMany(o => o.Aliases)
            .Append("--help")
            .Append("--project") // dotnet run's own option in the example lines
            .ToHashSet(StringComparer.Ordinal);

        foreach (Match option in Regex.Matches(output, @"(?<![\w-])--[a-z][a-z-]*"))
            Assert.Contains(option.Value, registeredOptions);

        // Every "-- <command>" in an example or usage line names a known command.
        foreach (Match invocation in Regex.Matches(output, @"\s--\s([a-z][a-z-]*)"))
            Assert.Contains(invocation.Groups[1].Value, CliHelpPrinter.KnownCommands);
    }

    private static IHost EmptyHost() => new HostBuilder().Build();

    private static IHost CentralOnlyHost(SqliteConnection connection) =>
        new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddDbContext<CentralDbContext>(options => options.UseSqlite(connection));
                services.AddSingleton<ISecretManager, UnusedSecretManager>();
            })
            .Build();

    private static async Task<(int Code, string Output)> CaptureAsync(Func<Task<int>> action)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        await using var writer = new StringWriter();
        try
        {
            Console.SetOut(writer);
            Console.SetError(writer);
            var code = await action();
            return (code, writer.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private sealed class UnusedSecretManager : ISecretManager
    {
        public Task<(string EncryptedBase64, int KeyVersion)> EncryptAsync(string plaintext, CancellationToken ct) =>
            throw new InvalidOperationException("No secret may be encrypted by these tests.");

        public Task<string> DecryptAsync(string encryptedBase64, int keyVersion, CancellationToken ct) =>
            throw new InvalidOperationException("No tenant connection string may be decrypted by these tests.");
    }
}
