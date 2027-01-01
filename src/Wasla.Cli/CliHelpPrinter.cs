using Wasla.Application.Orders;

namespace Wasla.Cli;

internal static class CliHelpPrinter
{
    private static readonly string[] TenantCommands =
    [
        "add-tenant",
        "provision-signup-request",
        "create-pilot-invitation",
        "renew-pilot-invitation",
        "list-tenants",
        "delete-tenant",
        "reset-tenant-db",
        "reset-all-tenant-dbs",
        "seed-tenant-admin",
        "update-tenant-profile",
        "adopt-yemeksepeti-connection"
    ];

    private static readonly string[] MigrationCommands =
    [
        "migrate-central",
        "seed-turkey-reference-data",
        "seed-address-reference-data",
        "migrate-tenant",
        "migrate-all-tenants",
        "migration-status"
    ];

    private static readonly string[] UtilityCommands =
    [
        "encrypt",
        "hash-password",
        "generate-print-bridge-token",
        "seed-print-job",
        "list-print-jobs",
        "meal-webhook-registration",
        "meal-webhook-inbox",
        "help"
    ];

    private static readonly string[] CentralAdminCommands =
    [
        "add-central-admin",
        "reset-central-admin-password",
        "list-central-admins"
    ];

    private static readonly string[] AccountCommands =
    [
        "create-user",
        "reset-password"
    ];

    private static readonly string[] DataProtectionCommands =
    [
        "pilot-applications-retention",
        "count-order-customer-data"
    ];

    private static readonly HashSet<string> AllCommands = new(
        TenantCommands
            .Concat(MigrationCommands)
            .Concat(CentralAdminCommands)
            .Concat(AccountCommands)
            .Concat(DataProtectionCommands)
            .Concat(UtilityCommands),
        StringComparer.OrdinalIgnoreCase);

    public static void PrintGeneralHelp()
    {
        Console.WriteLine("Wasla CLI");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- <command> [options]");
        Console.WriteLine();

        Console.WriteLine("Tenant commands:");
        Console.WriteLine("  add-tenant                Create a tenant, tenant database, migrations and first admin user.");
        Console.WriteLine("  provision-signup-request  Provision a paid PendingRegistration into a live tenant, or prepare a pilot invitation's tenant.");
        Console.WriteLine("  create-pilot-invitation   Create a single-use free pilot invitation with a fixed panel address; prints the link once.");
        Console.WriteLine("  renew-pilot-invitation    Replace an uncompleted pilot invitation's link with a new one and validity.");
        Console.WriteLine("  list-tenants              List tenants from CentralDb.");
        Console.WriteLine("  delete-tenant             Delete tenant record and drop tenant database. Requires --confirm.");
        Console.WriteLine("  reset-tenant-db           Drop/recreate a single tenant database. Requires --confirm.");
        Console.WriteLine("  reset-all-tenant-dbs      Drop/recreate all active tenant databases. Requires --confirm.");
        Console.WriteLine("  seed-tenant-admin         Create an Owner admin user for a tenant DB if missing.");
        Console.WriteLine("  update-tenant-profile     Set the business phone, city or country.");
        Console.WriteLine("  adopt-yemeksepeti-connection Move a Yemeksepeti connection made before WAS-328 to a setup; plan unless --apply.");
        Console.WriteLine();

        Console.WriteLine("Migration commands:");
        Console.WriteLine("  migrate-central           Apply pending CentralDb migrations.");
        Console.WriteLine("  seed-turkey-reference-data Seed all 81 Turkish cities and districts into CentralDb.");
        Console.WriteLine("  seed-address-reference-data Import address reference data (country, city, district; with --source the neighbourhood and street catalog).");
        Console.WriteLine("  migrate-tenant            Apply pending TenantDb migrations for one tenant.");
        Console.WriteLine("  migrate-all-tenants       Apply pending TenantDb migrations for all active tenants.");
        Console.WriteLine("  migration-status          Show CentralDb and TenantDb migration status; --require-current gates a release.");
        Console.WriteLine();

        Console.WriteLine("Central admin commands:");
        Console.WriteLine("  add-central-admin          Create a central admin user in CentralDb.");
        Console.WriteLine("  reset-central-admin-password Reset a central admin password in CentralDb.");
        Console.WriteLine("  list-central-admins        List central admin users (safe fields only).");
        Console.WriteLine();

        Console.WriteLine("Account commands:");
        Console.WriteLine("  create-user               Add a user with a role to an existing active tenant.");
        Console.WriteLine("  reset-password            Reset an existing central or tenant user password.");
        Console.WriteLine();

        Console.WriteLine("Data protection commands:");
        Console.WriteLine("  pilot-applications-retention Delete pilot applications 90 days after their last activity; --dry-run lists them only.");
        Console.WriteLine("  count-order-customer-data Count the orders whose customer data is due for removal, per tenant; changes nothing.");
        Console.WriteLine();

        Console.WriteLine("Utility commands:");
        Console.WriteLine("  encrypt                   Encrypt a plaintext value using ENCRYPTION_MASTER_KEY.");
        Console.WriteLine("  hash-password             Print a BCrypt hash (no configuration or master key required).");
        Console.WriteLine("  generate-print-bridge-token Register a Print Bridge device and print a one-time agent token.");
        Console.WriteLine("  seed-print-job            Create a pending receipt PrintJob for Print Bridge testing.");
        Console.WriteLine("  list-print-jobs           List recent PrintJobs for a tenant (dev/testing).");
        Console.WriteLine("  meal-webhook-registration Trendyol GO Meal webhook: compare the registration with the restaurants' sellers, or change it.");
        Console.WriteLine("  meal-webhook-inbox        Trendyol GO Meal webhook: list the stored events or replay one.");
        Console.WriteLine("  help                      Show CLI help.");
        Console.WriteLine();

        Console.WriteLine("Examples:");
        Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- add-tenant --name \"Ahmet Pizza\" --slug ahmet --domain ahmet.Wasla.local --admin-email admin@ahmet.com --admin-password \"Test123!\" --admin-name \"Ahmet Admin\"");
        Console.WriteLine();
        Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- list-tenants");
        Console.WriteLine();
        Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- migrate-all-tenants");
        Console.WriteLine();
        Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- delete-tenant --slug ahmet --confirm");
        Console.WriteLine();

        Console.WriteLine("Warning:");
        Console.WriteLine("  delete-tenant, reset-tenant-db and reset-all-tenant-dbs are destructive commands.");
        Console.WriteLine("  They require --confirm and are blocked in Production unless --force-production is explicitly provided.");
        Console.WriteLine("  With no DOTNET_ENVIRONMENT/ASPNETCORE_ENVIRONMENT set, the CLI counts as Production.");
        Console.WriteLine("  They refuse CentralDb, SQL Server system databases, a database named by more than one tenant,");
        Console.WriteLine("  and a tenant whose connection string targets a database other than its registered one.");
    }

    public static void PrintCommandHelp(string command)
    {
        if (!AllCommands.Contains(command))
        {
            Console.WriteLine($"Unknown command: {command}");
            Console.WriteLine();
            PrintGeneralHelp();
            return;
        }

        switch (command.ToLowerInvariant())
        {
            case "add-tenant":
                Console.WriteLine("add-tenant");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  add-tenant --name <name> --slug <slug> --domain <domain> --admin-email <email> --admin-password <password> --admin-name <name>");
                Console.WriteLine("               [--business-phone <phone>] [--city <city>] [--country <country>]");
                Console.WriteLine();
                Console.WriteLine("Also records the tenant membership. Its contact is a business phone");
                Console.WriteLine("and a city or country; without them, set them later with update-tenant-profile.");
                Console.WriteLine();
                Console.WriteLine("The tenant database is created on --sql-server, or on TenantDb:ServerInstance.");
                Console.WriteLine("There is no default server: without one, nothing is created.");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- add-tenant --name \"Ahmet Pizza\" --slug ahmet --domain ahmet.Wasla.local --admin-email admin@ahmet.com --admin-password \"Test123!\" --admin-name \"Ahmet Admin\" --business-phone \"+90 212 000 00 00\" --city Istanbul");
                return;

            case "update-tenant-profile":
                Console.WriteLine("update-tenant-profile");
                Console.WriteLine();
                Console.WriteLine("Sets the business contact. Creates the tenant's");
                Console.WriteLine("membership row when missing. Omitted fields keep their value; repeating a call changes nothing.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  update-tenant-profile --tenant <slug-or-id> [--business-phone <phone>] [--city <city>] [--country <country>]");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- update-tenant-profile --tenant ahmet --business-phone \"+90 212 000 00 00\" --city Istanbul");
                return;

            case "adopt-yemeksepeti-connection":
                Console.WriteLine("adopt-yemeksepeti-connection");
                Console.WriteLine();
                Console.WriteLine("Moves a tenant's Yemeksepeti connection made before WAS-328 to a setup in CentralDb. The connection keeps");
                Console.WriteLine("its store id as the setup's Remote ID, so Yemeksepeti's mapping and the stored orders stay as they are.");
                Console.WriteLine("The setup is Connected when Wasla already stored an order for it, otherwise it awaits the first order.");
                Console.WriteLine("The connection's stored credentials are cleared: Wasla's plugin credentials are server secrets.");
                Console.WriteLine("Without --apply it prints the plan and writes nothing; running it again changes nothing more.");
                Console.WriteLine("It prints no credential. Needs the CentralDb migration AddYemeksepetiRestaurantLinks.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  adopt-yemeksepeti-connection --slug <tenant-slug> --restaurant <yemeksepeti-link-or-code> [--apply]");
                Console.WriteLine();
                Console.WriteLine("Example (fake values):");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- adopt-yemeksepeti-connection --slug demo-burger --restaurant ab12");
                return;

            case "create-pilot-invitation":
                Console.WriteLine("create-pilot-invitation");
                Console.WriteLine();
                Console.WriteLine("Creates a single-use, time-limited free pilot invitation for one restaurant. It records the fixed");
                Console.WriteLine("panel address and the prefilled details as a PilotInvited registration and prints the link once.");
                Console.WriteLine("It refuses, writing nothing, when the address is used by a tenant or held by a registration.");
                Console.WriteLine("No payment, billing record or SMS is involved. Prepare the panel next with provision-signup-request;");
                Console.WriteLine("share the link only after the panel's certificate and database are ready.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  create-pilot-invitation --slug <slug> --business-name <name> --owner-name <name> --city <city> --district <district>");
                Console.WriteLine("    [--neighborhood <name>] [--street-address <text>] [--postal-code <code>] [--address-note <text>] --plan Starter|Pro|ProPlus [--valid-days 1-30]");
                Console.WriteLine();
                Console.WriteLine("Example (fake values):");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- create-pilot-invitation --slug demo-burger --business-name \"Demo Burger\" --owner-name \"Demo Owner\" --city Sakarya --district Akyazı --plan Starter");
                return;

            case "renew-pilot-invitation":
                Console.WriteLine("renew-pilot-invitation");
                Console.WriteLine();
                Console.WriteLine("Replaces the link of a pilot invitation that was not completed and sets a new validity from now.");
                Console.WriteLine("The previous link and the unfinished forms it opened stop working. A completed invitation is refused.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  renew-pilot-invitation --registration-id <guid> [--valid-days 1-30]");
                return;

            case "provision-signup-request":
                Console.WriteLine("provision-signup-request");
                Console.WriteLine();
                Console.WriteLine("Provisions a PaymentSucceeded PendingRegistration into a live tenant, or prepares a PilotInvited");
                Console.WriteLine("registration's tenant (database, registry, membership) without an owner user and without payment.");
                Console.WriteLine("Uses the stored PasswordHash for the first owner user (no plaintext password).");
                Console.WriteLine("The tenant database is created on --sql-server, or on TenantDb:ServerInstance.");
                Console.WriteLine("There is no default server: without one, nothing is created.");
                Console.WriteLine("--force only retries a registration marked Provisioned without a tenant row; it never adopts a");
                Console.WriteLine("database that lacks this registration's ownership marker.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  provision-signup-request --registration-id <guid> [--dry-run] [--force] [--sql-server <instance>] [--sql-auth trusted|sql:user:pass]");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- provision-signup-request --registration-id 00000000-0000-0000-0000-000000000001");
                return;

            case "delete-tenant":
                Console.WriteLine("delete-tenant (DESTRUCTIVE)");
                Console.WriteLine();
                Console.WriteLine("What it does:");
                Console.WriteLine("  - Drops the tenant database (TenantDb)");
                Console.WriteLine("  - Deletes the Tenant record from CentralDb");
                Console.WriteLine();
                Console.WriteLine("Safety:");
                Console.WriteLine("  - Requires --confirm");
                Console.WriteLine("  - Blocked in Production unless --force-production is provided");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  delete-tenant --slug <slug> --confirm");
                Console.WriteLine("  delete-tenant --tenant-id <guid> --confirm");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- delete-tenant --slug ahmet --confirm");
                return;

            case "reset-tenant-db":
                Console.WriteLine("reset-tenant-db (DESTRUCTIVE)");
                Console.WriteLine();
                Console.WriteLine("What it does:");
                Console.WriteLine("  - Keeps the CentralDb Tenant record");
                Console.WriteLine("  - Drops + recreates the TenantDb (all users/orders/platform connections/etc are deleted)");
                Console.WriteLine("  - Applies all TenantDb migrations");
                Console.WriteLine();
                Console.WriteLine("Safety:");
                Console.WriteLine("  - Requires --confirm");
                Console.WriteLine("  - Blocked in Production unless --force-production is provided");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  reset-tenant-db --slug <slug> --confirm");
                Console.WriteLine("  reset-tenant-db --tenant-id <guid> --confirm");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- reset-tenant-db --slug ahmet --confirm");
                Console.WriteLine();
                Console.WriteLine("Tip:");
                Console.WriteLine("  After reset, recreate admin user with seed-tenant-admin.");
                return;

            case "reset-all-tenant-dbs":
                Console.WriteLine("reset-all-tenant-dbs (DESTRUCTIVE)");
                Console.WriteLine();
                Console.WriteLine("What it does:");
                Console.WriteLine("  - Keeps CentralDb Tenant records");
                Console.WriteLine("  - Drops + recreates + migrates ALL active TenantDbs (all tenant data is deleted)");
                Console.WriteLine();
                Console.WriteLine("Safety:");
                Console.WriteLine("  - Requires --confirm");
                Console.WriteLine("  - Blocked in Production unless --force-production is provided");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  reset-all-tenant-dbs --confirm");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- reset-all-tenant-dbs --confirm");
                return;

            case "migrate-all-tenants":
                Console.WriteLine("migrate-all-tenants");
                Console.WriteLine();
                Console.WriteLine("What it does:");
                Console.WriteLine("  Applies pending TenantDb migrations to all active tenants.");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- migrate-all-tenants");
                return;

            case "migration-status":
                Console.WriteLine("migration-status");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  migration-status [--require-current]");
                Console.WriteLine("  --require-current fails when CentralDb or any active TenantDb is pending, unknown, or unreadable.");
                return;

            case "encrypt":
                Console.WriteLine("encrypt");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  encrypt <plaintext>");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- encrypt \"fake-trendyol-key\"");
                return;

            case "hash-password":
                Console.WriteLine("hash-password");
                Console.WriteLine();
                Console.WriteLine("Prints a BCrypt hash of the given password.");
                Console.WriteLine("Does not use ENCRYPTION_MASTER_KEY.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  hash-password --password <plaintext>");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- hash-password --password \"Test123!\"");
                return;

            case "add-central-admin":
                Console.WriteLine("add-central-admin");
                Console.WriteLine();
                Console.WriteLine("Creates a central admin user in CentralDb.");
                Console.WriteLine("Usage:");
                Console.WriteLine("  add-central-admin --email <email> --password <password> --display-name <name>");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- add-central-admin --email admin@Wasla.com --password \"Test123!\" --display-name \"Central Admin\"");
                return;

            case "reset-central-admin-password":
                Console.WriteLine("reset-central-admin-password");
                Console.WriteLine();
                Console.WriteLine("Resets the password for a central admin user (CentralDb).");
                Console.WriteLine("Usage:");
                Console.WriteLine("  reset-central-admin-password --email <email> --password <newPassword>");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- reset-central-admin-password --email admin@Wasla.com --password \"NewPassword123!\"");
                return;

            case "create-user":
                Console.WriteLine("create-user");
                Console.WriteLine();
                Console.WriteLine("Adds a user to an existing, active tenant's database. A local administrative command for");
                Console.WriteLine("server operators: it needs ENCRYPTION_MASTER_KEY and access to CentralDb and the tenant");
                Console.WriteLine("database. Tenant Owners add users on the Web panel's Users page (/settings/users) instead.");
                Console.WriteLine();
                Console.WriteLine("--role is one of: Owner, Manager, Kitchen, Cashier, Viewer (by name).");
                Console.WriteLine("--email must be a valid email address that no user of this tenant has yet.");
                Console.WriteLine("--password must have at least 8 characters. Only its BCrypt hash is stored; it is never printed.");
                Console.WriteLine("Nothing is created when a check fails.");
                Console.WriteLine();
                Console.WriteLine("--password is visible in shell history and in the process list while the command runs.");
                Console.WriteLine("To keep the real password out of both, create the user with a temporary password and set");
                Console.WriteLine("the real one with reset-password --scope tenant, which prompts for it.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  create-user --tenant-slug <slug> --email <email> --password <password> --role <role> [--name <full name>]");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- create-user --tenant-slug demo --email kitchen@example.com --password \"Fake-password-1\" --role Kitchen --name \"Demo Kitchen\"");
                return;

            case "reset-password":
                Console.WriteLine("reset-password");
                Console.WriteLine();
                Console.WriteLine("Resets the password of an existing account. Does not create users.");
                Console.WriteLine("The new password is prompted interactively and is not accepted as --password.");
                Console.WriteLine("--dry-run resolves the account and writes nothing.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  reset-password --scope central --email <email> [--dry-run]");
                Console.WriteLine("  reset-password --scope tenant --tenant <slug-or-id> --email <email> [--dry-run]");
                Console.WriteLine();
                Console.WriteLine("Examples:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli\\Wasla.Cli.csproj -- reset-password --scope central --email user@example.com");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli\\Wasla.Cli.csproj -- reset-password --scope tenant --tenant mengen --email user@example.com");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli\\Wasla.Cli.csproj -- reset-password --scope central --email user@example.com --dry-run");
                return;

            case "meal-webhook-registration":
                Console.WriteLine("meal-webhook-registration");
                Console.WriteLine();
                Console.WriteLine("Without an action: reads the registration at Trendyol GO, prints whether it is on and every difference from what Wasla");
                Console.WriteLine("wants, and changes nothing. The wanted sellers are those of the restaurants with an active Trendyol GO connection.");
                Console.WriteLine("Exit code 0: on and without a difference. 3: a difference, or switched off. Any other code: it could not be read.");
                Console.WriteLine();
                Console.WriteLine("  --apply                 Add the missing sellers, each with its restaurant's stored key, and remove those no restaurant uses.");
                Console.WriteLine("                          The last seller is never removed.");
                Console.WriteLine("  --enable, --disable     Switch the registration on (only when address and events are right) or off.");
                Console.WriteLine("  --new-secret <file>     Write a new header secret to a new file and print its SHA-256. Asks Trendyol GO nothing.");
                Console.WriteLine("  --send-secret <file>    Register TrendyolGoMealWebhook:PublicBaseUrl, the events and that secret, then delete the file.");
                Console.WriteLine("                          Refused until the secret's SHA-256 is in TrendyolGoMealWebhook:SecretSha256.");
                Console.WriteLine("  --refresh-token         Replace the token in --token-file with a new one.");
                Console.WriteLine("  --print-request <slug>  Print the text Trendyol GO makes a registration from. It holds nothing secret.");
                Console.WriteLine("  --stage                 The test shop's registration at the stage API; with it also --test-order.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  meal-webhook-registration --name <name> --token-file <path> [--stage] [one action]");
                Console.WriteLine("  meal-webhook-registration --name <name> --print-request <slug>");
                Console.WriteLine("  meal-webhook-registration --new-secret <file>");
                return;

            case "pilot-applications-retention":
                Console.WriteLine("pilot-applications-retention");
                Console.WriteLine();
                Console.WriteLine("Deletes pilot applications whose last activity (received, status change or recorded contact) is 90 days or more ago,");
                Console.WriteLine("each in its own transaction with a destruction record (ids and codes only), skipping one whose team notification is");
                Console.WriteLine("being sent. Then removes destruction records older than three years. Contact form messages are never touched.");
                Console.WriteLine("Prints ids, statuses and UTC dates only. Exit code 1 when a deletion failed; the next run tries again.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  pilot-applications-retention [--dry-run] [--batch-size <1-1000>]");
                return;

            case "count-order-customer-data":
                Console.WriteLine("count-order-customer-data");
                Console.WriteLine();
                Console.WriteLine($"Counts, for every tenant on Wasla Orders (inactive ones too), the orders that ended {OrderCustomerDataRetention.PeriodDays} days or more ago and");
                Console.WriteLine("still hold the customer's data, their stored receipts, the provider notices of that age, and, apart from them, the orders");
                Console.WriteLine("of that age that never ended and so keep their data. Prints counts only and changes nothing. The removal itself runs");
                Console.WriteLine("in Wasla.Worker while OrderCustomerDataRemoval:Enabled is true. Exit code 1 when a tenant could not be counted.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  count-order-customer-data");
                return;

            case "meal-webhook-inbox":
                Console.WriteLine("meal-webhook-inbox");
                Console.WriteLine();
                Console.WriteLine("Lists the newest stored webhook events of every restaurant, or of --slug: deliveries, processing state and outcome. Identifiers only.");
                Console.WriteLine("--replay queues a Failed or Processed event again; processing is idempotent.");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  meal-webhook-inbox [--limit <n>] [--slug <slug>] [--replay <event-id>]");
                return;

            case "list-central-admins":
                Console.WriteLine("list-central-admins");
                Console.WriteLine();
                Console.WriteLine("Lists central admin users (safe output only).");
                Console.WriteLine("Usage:");
                Console.WriteLine("  list-central-admins");
                return;

            case "seed-address-reference-data":
                Console.WriteLine("seed-address-reference-data");
                Console.WriteLine();
                Console.WriteLine("Usage:");
                Console.WriteLine("  seed-address-reference-data [--source <data/jsonl folder>] [--dry-run] [--report <file.json>]");
                Console.WriteLine();
                Console.WriteLine("Without --source: seeds the country, Türkiye's cities and districts, and imports no neighbourhood or street.");
                Console.WriteLine("With --source: also imports the pinned neighbourhood and street catalog. Every source file is first");
                Console.WriteLine("checked against the embedded manifest (size and SHA-256); any difference stops the command.");
                Console.WriteLine("--dry-run validates and plans against CentralDb and writes nothing, not even cities and districts.");
                Console.WriteLine("Existing rows keep their ids and names; nothing is deleted or deactivated. A stopped import is");
                Console.WriteLine("resumed by running it again. See docs/operations/address-reference-data.md.");
                Console.WriteLine();
                Console.WriteLine("Example:");
                Console.WriteLine("  dotnet run --project src\\Wasla.Cli -- seed-address-reference-data --source /srv/turkey-geo-api/data/jsonl --dry-run --report dry-run.json");
                return;

            default:
                Console.WriteLine($"{command}");
                Console.WriteLine();
                Console.WriteLine("Use:");
                Console.WriteLine($"  dotnet run --project src\\Wasla.Cli -- --help");
                Console.WriteLine("Or:");
                Console.WriteLine($"  dotnet run --project src\\Wasla.Cli -- help {command}");
                return;
        }
    }

    public static bool IsKnownCommand(string command) => AllCommands.Contains(command);

    /// <summary>Every command name the early gate in Program.cs accepts.</summary>
    internal static IReadOnlyCollection<string> KnownCommands => AllCommands;
}

