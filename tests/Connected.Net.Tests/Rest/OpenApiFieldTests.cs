using Connected.Annotations;
using Connected.Configuration.Authentication;
using Connected.Configuration;
using Connected.Net.Rest.OpenApi.Configuration;
using Connected.Net.Rest.OpenApi.Documentation;
using Connected.Net.Rest.OpenApi.Generation;
using Connected.Runtime;
using Connected.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.Reflection;

namespace Connected.Net.Tests.Rest;

/// <summary>
/// Checks that the document tells what a field is for and when it is required. A program writing to the API has nothing
/// else to go by: what the document leaves out it learns from refusals, one at a time.
/// </summary>
[TestClass]
public sealed class OpenApiFieldTests
{
	/// <summary>The class is what a request is validated against, so what it requires is required.</summary>
	[TestMethod]
	public async Task AFieldRequiredByTheImplementingClassIsRequired()
	{
		var body = await Body();

		CollectionAssert.AreEquivalent(new[] { "code", "parent" }, body.Required.ToArray());
	}

	/// <summary>Remarks hold the rules of a field, such as when it is needed.</summary>
	[TestMethod]
	public async Task RemarksFollowTheSummary()
	{
		var body = await Body();

		StringAssert.StartsWith(body.Properties["parent"].Description, "The code of the site the machine stands in.");
		StringAssert.Contains(body.Properties["parent"].Description, "The site must exist first.");
	}

	/// <summary>The names of an enum do not explain themselves.</summary>
	[TestMethod]
	public async Task AnEnumFieldTellsWhatItsValuesMean()
	{
		var body = await Body();

		StringAssert.Contains(body.Properties["state"].Description, "Whether the machine is in use.");
		StringAssert.Contains(body.Properties["state"].Description, "Idle: Ready, but nothing runs on it.");
		StringAssert.Contains(body.Properties["state"].Description, "Down: Cannot run until it is repaired.");
	}

	/// <summary>A comment written only on the class still reaches the document.</summary>
	[TestMethod]
	public async Task ACommentOnTheClassStandsInForAMissingOne()
	{
		var body = await Body();

		Assert.AreEqual("How many pieces one cycle makes.", body.Properties["cavities"].Description);
	}

	/// <summary>A Dto inside a Dto is described by the same rules.</summary>
	[TestMethod]
	public async Task ANestedDtoFollowsTheSameRules()
	{
		var document = await Generate(Services());
		var nested = document.Components.Schemas.Single(f => f.Value.Properties.ContainsKey("reading")).Value;

		CollectionAssert.AreEquivalent(new[] { "reading" }, nested.Required.ToArray());
		StringAssert.Contains(nested.Properties["reading"].Description, "In hours, never in minutes.");
	}

	/// <summary>A Dto nobody registered, or one that cannot be created, does not take the document down.</summary>
	[TestMethod]
	public async Task ADtoWithoutAClassIsDescribedFromItsContract()
	{
		var missing = await Generate(new ServiceCollection().BuildServiceProvider());
		var failing = await Generate(new ServiceCollection().AddTransient<IInsertMachineDto>(_ => throw new InvalidOperationException("no")).BuildServiceProvider());

		foreach (var document in new[] { missing, failing })
		{
			var body = Body(document);

			Assert.AreEqual(0, body.Required.Count);
			StringAssert.StartsWith(body.Properties["parent"].Description, "The code of the site");
		}
	}

	private static async Task<OpenApiSchema> Body() => Body(await Generate(Services()));

	private static OpenApiSchema Body(OpenApiDocument document) => document.Paths.Single().Value.Operations[OperationType.Post].RequestBody.Content["application/json"].Schema;

	private static ServiceProvider Services() => new ServiceCollection()
		.AddTransient<IInsertMachineDto, InsertMachineDto>()
		.AddTransient<IMeterDto, MeterDto>()
		.BuildServiceProvider();

	private static async Task<OpenApiDocument> Generate(IServiceProvider services) =>
		await new OpenApiDocumentGenerator(new Dependencies(), new NoConfiguration(), new Options(), new XmlDocumentationProvider(NullLogger<XmlDocumentationProvider>.Instance),
			new DtoImplementations(services, NullLogger<DtoImplementations>.Instance)).Generate();

	/// <summary>An assembly holding only the service below, so the document has one path.</summary>
	private sealed class OneService : Assembly
	{
		public override Type[] GetTypes() => [typeof(MachineService)];
	}

	private sealed class Dependencies : IRuntimeService
	{
		public Task<IImmutableList<Assembly>> QueryDependencies() => Task.FromResult<IImmutableList<Assembly>>([new OneService()]);
		public Task<IImmutableList<IStartup>> QueryStartups() => throw new NotSupportedException();
		public Task<IImmutableList<Assembly>> QueryUpdatedDependencies() => throw new NotSupportedException();
		public Task<StartOptions> SelectStartOptions() => throw new NotSupportedException();
		public Task<Platform> SelectPlatform() => throw new NotSupportedException();
		public Task<Connectivity> SelectConnectivity() => throw new NotSupportedException();
		public Task<Optimization> SelectOptimization() => throw new NotSupportedException();
		public Task<IImmutableList<Type>> QueryMiddlewares() => throw new NotSupportedException();
	}

	private sealed class NoConfiguration : IConfigurationService, IRoutingConfiguration
	{
		public IAuthenticationConfiguration Authentication => throw new NotSupportedException();
		public IStorageConfiguration Storage => throw new NotSupportedException();
		public IRoutingConfiguration Routing => this;
		public string? BaseUrl => null;
		public string? RoutingServerUrl => null;
	}

	private sealed class Options : IOptionsMonitor<OpenApiOptions>
	{
		public OpenApiOptions CurrentValue { get; } = new();
		public OpenApiOptions Get(string? name) => CurrentValue;
		public IDisposable? OnChange(Action<OpenApiOptions, string?> listener) => null;
	}
}

/// <summary>Whether a machine is in use.</summary>
public enum MachineState
{
	/// <summary>Ready, but nothing runs on it.</summary>
	Idle = 0,

	/// <summary>Cannot run until it is repaired.</summary>
	Down = 1
}

public interface IInsertMachineDto : IDto
{
	/// <summary>The machine's own code.</summary>
	string Code { get; set; }

	/// <summary>The code of the site the machine stands in.</summary>
	/// <remarks>The site must exist first.</remarks>
	string Parent { get; set; }

	/// <summary>Whether the machine is in use.</summary>
	MachineState? State { get; set; }

	int? Cavities { get; set; }

	/// <summary>The machine's hour meter.</summary>
	IMeterDto? Meter { get; set; }
}

public interface IMeterDto : IDto
{
	/// <summary>What the meter shows.</summary>
	/// <remarks>In hours, never in minutes.</remarks>
	double Reading { get; set; }
}

internal sealed class InsertMachineDto : Dto, IInsertMachineDto
{
	[Required]
	public string Code { get; set; } = default!;

	[Required]
	public string Parent { get; set; } = default!;

	public MachineState? State { get; set; }

	/// <summary>How many pieces one cycle makes.</summary>
	public int? Cavities { get; set; }

	public IMeterDto? Meter { get; set; }
}

internal sealed class MeterDto : Dto, IMeterDto
{
	[Required]
	public double Reading { get; set; }
}

[Service]
public interface IMachineService
{
	/// <summary>Adds a machine.</summary>
	[ServiceOperation(ServiceOperationVerbs.Post)]
	Task Insert(IInsertMachineDto dto);
}

internal sealed class MachineService : IMachineService
{
	public Task Insert(IInsertMachineDto dto) => Task.CompletedTask;
}
