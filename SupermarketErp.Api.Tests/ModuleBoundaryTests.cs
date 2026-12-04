using System.Text.RegularExpressions;

namespace SupermarketErp.Api.Tests;

/// <summary>
/// Executable architecture rules for the modular monolith. All modules share one database context (a sale must
/// commit POS and Inventory changes atomically), so nothing in the compiler stops a module from reading another
/// module's tables. These tests do. They scan the source of each feature folder:
///
///   1. A module only touches the tables (DbSets) and entity classes it owns. Anything else goes through the
///      owning module's public contract (e.g. IInventoryStock, IPricingCalculator, IAuthService).
///   2. A module only depends on the modules it is explicitly allowed to (the arrows below).
///
/// To let a module depend on another, change the table below on purpose, in the same change that justifies it.
/// </summary>
public sealed partial class ModuleBoundaryTests
{
    /// <summary>Who owns which DbSet / entity. The outbox is platform infrastructure that every module may use.</summary>
    private static readonly Dictionary<string, string[]> Owned = new()
    {
        ["Auth"] = ["AppUsers|AppUserEntity"],
        ["Inventory"] = ["Products|ProductEntity", "ProductFamilies|ProductFamilyEntity", "StockLevels|StockLevelEntity",
            "LotEntries|LotEntryEntity", "Lots|LotEntity"],
        ["Pricing"] = ["ProductPrices|ProductPriceEntity", "Promotions|PromotionEntity"],
        ["Pos"] = ["Tills|TillEntity", "CashSessions|CashSessionEntity", "PosTransactions|PosTransactionEntity",
            "TransactionLines|TransactionLineEntity"],
        ["Procurement"] = ["Suppliers|SupplierEntity", "PurchaseOrders|PurchaseOrderEntity",
            "PurchaseOrderLines|PurchaseOrderLineEntity", "LowStockAlerts|LowStockAlertEntity"],
        ["Finance"] = ["JournalEntries|JournalEntryEntity", "JournalLines|JournalLineEntity", "LedgerEntries|LedgerEntryEntity",
            "SupplierInvoices|SupplierInvoiceEntity", "SupplierPayments|SupplierPaymentEntity"],
        ["Ecommerce"] = ["Carts|CartEntity", "CartItems|CartItemEntity", "OnlineOrders|OnlineOrderEntity",
            "OnlineOrderLines|OnlineOrderLineEntity", "StripeCheckouts|StripeCheckoutEntity"],
    };

    private static readonly string[] Platform = ["DotnetOutbox", "DotnetOutboxEntity"];

    /// <summary>module -> modules it may depend on.</summary>
    private static readonly Dictionary<string, string[]> MayDependOn = new()
    {
        ["Auth"] = [],
        ["Inventory"] = ["Auth"],
        ["Pricing"] = ["Auth", "Inventory"],
        ["Pos"] = ["Auth", "Inventory", "Pricing"],
        ["Ecommerce"] = ["Auth", "Inventory", "Pricing"],
        ["Procurement"] = ["Auth", "Inventory"],
        // Finance matches supplier invoices to goods receipts, read through IPurchaseOrderLookup.
        ["Finance"] = ["Auth", "Procurement"],
    };

    [Fact]
    public void Every_feature_folder_is_covered_by_the_rules()
    {
        var folders = Modules().Select(m => m.Name).Order().ToArray();
        Assert.Equal(MayDependOn.Keys.Order().ToArray(), folders); // a new module must be added to the tables above
    }

    [Fact]
    public void Modules_only_touch_tables_and_entities_they_own()
    {
        var owner = new Dictionary<string, string>(); // DbSet or entity name -> module
        foreach (var (module, pairs) in Owned)
            foreach (var name in pairs.SelectMany(p => p.Split('|')))
                owner[name] = module;
        var identifier = new Regex(@"\b(" + string.Join("|", owner.Keys) + @")\b");

        var violations = new List<string>();
        foreach (var (module, files) in Modules().Select(m => (m.Name, m.Files)))
            foreach (var file in files)
                foreach (var (number, line) in CodeLines(file))
                    foreach (Match match in identifier.Matches(line))
                        if (owner[match.Value] != module && !Platform.Contains(match.Value))
                            violations.Add($"{module}: {Relative(file)}:{number} uses {match.Value} (owned by {owner[match.Value]})");

        Assert.True(violations.Count == 0,
            "A module must not touch another module's tables or entities; call that module's public contract instead:\n  "
            + string.Join("\n  ", violations));
    }

    [Fact]
    public void Modules_only_depend_on_the_modules_they_are_allowed_to()
    {
        var violations = new List<string>();
        foreach (var (module, files) in Modules().Select(m => (m.Name, m.Files)))
            foreach (var file in files)
                foreach (var (number, line) in CodeLines(file))
                    foreach (Match match in FeatureReference().Matches(line))
                    {
                        var target = match.Groups[1].Value;
                        if (target != module && !MayDependOn[module].Contains(target))
                            violations.Add($"{module} -> {target}: {Relative(file)}:{number}");
                    }

        Assert.True(violations.Count == 0, "Forbidden module dependencies:\n  " + string.Join("\n  ", violations));
    }

    // ---- layers inside a module ------------------------------------------------------------

    /// <summary>
    /// Application services that still use the database context directly. This list may only shrink: new use cases
    /// load aggregates through a repository and save through the unit of work. Remove a name once it is migrated.
    /// </summary>
    private static readonly string[] ApplicationServicesStillUsingTheDbContext =
    [
        @"Auth\Application\Services\AuthService.cs",
        @"Ecommerce\Application\Services\StripeCheckout.cs",
        @"Inventory\Application\Services\InventoryStock.cs",
        @"Pricing\Application\Services\PricingService.cs",
    ];

    [Fact]
    public void Controllers_and_endpoints_do_not_touch_the_database_or_repositories()
    {
        var forbidden = new Regex(@"\b(BusinessDbContext|AuthDbContext|\w+Repository)\b");
        var violations = Layer("Presentation").SelectMany(file => CodeLines(file)
            .Where(line => forbidden.IsMatch(line.Text)).Select(line => $"{Relative(file)}:{line.Number} {forbidden.Match(line.Text).Value}"));

        Assert.True(!violations.Any(), "Presentation must call application services only:\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void Domain_entities_do_not_depend_on_infrastructure_frameworks_or_other_modules()
    {
        var forbidden = new Regex(@"Microsoft\.EntityFrameworkCore|Microsoft\.AspNetCore|Microsoft\.Data|SupermarketErp\.Api\.Infrastructure|\b(BusinessDbContext|AuthDbContext)\b");
        var violations = new List<string>();
        foreach (var (module, files) in Modules().Select(m => (m.Name, m.Files)))
            foreach (var file in files.Where(f => IsInLayer(f, "Domain")))
                foreach (var (number, line) in CodeLines(file))
                {
                    if (forbidden.IsMatch(line)) violations.Add($"{Relative(file)}:{number} {forbidden.Match(line).Value}");
                    foreach (Match reference in FeatureReference().Matches(line))
                        if (reference.Groups[1].Value != module) violations.Add($"{Relative(file)}:{number} uses module {reference.Groups[1].Value}");
                }

        Assert.True(violations.Count == 0, "Domain code must be plain C#:\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void Business_failures_use_domain_exceptions_so_programming_errors_stay_server_errors()
    {
        // The API turns DomainException into 400/409. If features threw ArgumentException or InvalidOperationException
        // for business rules, a genuine bug raising the same type would be shown to callers as a "bad request".
        var generic = new Regex(@"new\s+(ArgumentException|InvalidOperationException)\b|catch\s*\(\s*(ArgumentException|InvalidOperationException)\b");
        var violations = Modules().SelectMany(m => m.Files).SelectMany(file => CodeLines(file)
            .Where(line => generic.IsMatch(line.Text)).Select(line => $"{Relative(file)}:{line.Number} {generic.Match(line.Text).Value}"));

        Assert.True(!violations.Any(), "Throw a DomainValidationException (400) or a ConflictException (409) instead:\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void The_outbox_processor_knows_no_module_tables()
    {
        // Reacting to an event is the owning module's business (an IOutboxHandler). The platform only moves events along.
        var processor = Path.Combine(FeaturesDirectory(), "..", "Infrastructure", "OutboxProcessor.cs");
        var module = new Regex(@"\b(finance|procurement|inventory|pricing|pos|ecommerce|auth)\.\w+|SqlCommand|SqlConnection", RegexOptions.IgnoreCase);
        var violations = CodeLines(processor).Where(line => module.IsMatch(line.Text))
            .Select(line => $"OutboxProcessor.cs:{line.Number} {module.Match(line.Text).Value}");

        Assert.True(!violations.Any(), "Move this into an IOutboxHandler of the module that owns it:\n  " + string.Join("\n  ", violations));
    }

    [Fact]
    public void Every_published_event_has_exactly_one_handler_and_every_handler_has_a_publisher()
    {
        var sources = Modules().SelectMany(m => m.Files).SelectMany(file => CodeLines(file).Select(line => (File: file, line.Text))).ToArray();
        var published = sources.SelectMany(x => Regex.Matches(x.Text, @"(?:Publish|OutboxWriter\.Write)(?:<[^>]*>)?\(\s*(?:db,\s*)?""(\w+)""").Select(m => m.Groups[1].Value))
            .Distinct().Order().ToArray();
        var handled = sources.SelectMany(x => Regex.Matches(x.Text, @"OutboxHandler<[^>]+>\(""(\w+)""\)").Select(m => m.Groups[1].Value))
            .Order().ToArray();

        Assert.NotEmpty(published);
        Assert.Equal(published, handled);
    }

    [Fact]
    public void Application_services_do_not_grow_new_dependencies_on_the_database_context()
    {
        var dbContext = new Regex(@"\b(BusinessDbContext|AuthDbContext)\b");
        var using_ = Layer("Application")
            .Where(file => CodeLines(file).Any(line => dbContext.IsMatch(line.Text)))
            .Select(Relative).Order().ToArray();

        Assert.Equal(ApplicationServicesStillUsingTheDbContext.Order().ToArray(), using_);
    }

    [Fact]
    public void The_dependency_rules_have_no_cycles()
    {
        foreach (var start in MayDependOn.Keys)
        {
            var seen = new HashSet<string>();
            var queue = new Queue<string>(MayDependOn[start]);
            while (queue.Count > 0)
            {
                var next = queue.Dequeue();
                Assert.NotEqual(start, next);
                if (seen.Add(next)) foreach (var further in MayDependOn[next]) queue.Enqueue(further);
            }
        }
    }

    // ---- scanning --------------------------------------------------------------------------

    [GeneratedRegex(@"\bSupermarketErp\.Api\.Features\.(\w+)\b")]
    private static partial Regex FeatureReference();

    private static IEnumerable<(string Name, string[] Files)> Modules()
    {
        var root = FeaturesDirectory();
        return Directory.GetDirectories(root).Select(directory =>
            (Path.GetFileName(directory), Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories)));
    }

    private static bool IsInLayer(string file, string layer) =>
        Relative(file).Split(Path.DirectorySeparatorChar).Contains(layer);

    private static IEnumerable<string> Layer(string layer) =>
        Modules().SelectMany(m => m.Files).Where(file => IsInLayer(file, layer));

    /// <summary>Code lines with line numbers, comments removed so prose mentioning a table does not count.</summary>
    private static IEnumerable<(int Number, string Text)> CodeLines(string file)
    {
        var inBlockComment = false;
        var number = 0;
        foreach (var raw in File.ReadLines(file))
        {
            number++;
            var line = raw;
            if (inBlockComment)
            {
                var end = line.IndexOf("*/", StringComparison.Ordinal);
                if (end < 0) continue;
                line = line[(end + 2)..];
                inBlockComment = false;
            }
            while (line.Contains("/*", StringComparison.Ordinal))
            {
                var start = line.IndexOf("/*", StringComparison.Ordinal);
                var end = line.IndexOf("*/", start + 2, StringComparison.Ordinal);
                if (end < 0) { line = line[..start]; inBlockComment = true; break; }
                line = line[..start] + line[(end + 2)..];
            }
            var comment = line.IndexOf("//", StringComparison.Ordinal);
            if (comment >= 0) line = line[..comment];
            if (line.Trim().Length > 0) yield return (number, line);
        }
    }

    private static string FeaturesDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "SupermarketErp.Api", "Features");
            if (Directory.Exists(candidate)) return candidate;
        }
        throw new DirectoryNotFoundException($"Could not find SupermarketErp.Api/Features above {AppContext.BaseDirectory}.");
    }

    private static string Relative(string file) => file[(FeaturesDirectory().Length + 1)..];
}
