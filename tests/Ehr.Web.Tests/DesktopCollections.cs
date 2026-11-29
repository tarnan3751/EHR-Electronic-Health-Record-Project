using Xunit;

namespace Ehr.Web.Tests;

// Desktop API test classes that share one WebApps (its PostgreSQL and apps), so CI starts one database for each group
// rather than one for each class. A collection's classes run one after another, never at once. None of them assumes a
// clean database or stubs it hasn't set itself: each creates its own accounts and patients, counts what it forwards and
// emails from where it starts, and resets the dictation stub before it dictates. Classes that change the shared clock or
// lock accounts out keep a WebApps of their own (DesktopAdminApiTests, DesktopSignInTests).
public static class DesktopCollections
{
    public const string Notes = "Desktop notes";

    public const string Orders = "Desktop orders";

    public const string ChartEditing = "Desktop chart editing";

    public const string Patients = "Desktop patients";
}

[CollectionDefinition(DesktopCollections.Notes)]
public sealed class DesktopNotesCollection : ICollectionFixture<WebApps>;

[CollectionDefinition(DesktopCollections.Orders)]
public sealed class DesktopOrdersCollection : ICollectionFixture<WebApps>;

[CollectionDefinition(DesktopCollections.ChartEditing)]
public sealed class DesktopChartEditingCollection : ICollectionFixture<WebApps>;

[CollectionDefinition(DesktopCollections.Patients)]
public sealed class DesktopPatientsCollection : ICollectionFixture<WebApps>;
