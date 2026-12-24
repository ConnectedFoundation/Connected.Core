using Connected.Net.Rest.Formatters;
using Connected.Reflection;
using Connected.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using System.ComponentModel.DataAnnotations;
using System.Text;

namespace Connected.Net.Tests.Rest;

/// <summary>
/// Checks that a value in a request that cannot be read is refused by the name of its field, and that a value left out, sent as
/// null or sent as 0 is not. A value dropped without a word is stored as missing, and the sender never learns of it.
/// </summary>
[TestClass]
public sealed class UnreadableValueTests
{
	/// <summary>Each value that is not what its field holds is refused, with the field and the value in the message.</summary>
	[TestMethod]
	[DataRow("""{ "at": "24.13.2026" }""", "at", "24.13.2026")]
	[DataRow("""{ "at": "" }""", "at", "")]
	[DataRow("""{ "at": 5 }""", "at", "5")]
	[DataRow("""{ "day": "tomorrow" }""", "day", "tomorrow")]
	[DataRow("""{ "starts": { "hour": 6, "minute": 0 } }""", "starts", "{ }")]
	[DataRow("""{ "amount": "a lot" }""", "amount", "a lot")]
	[DataRow("""{ "amount": " " }""", "amount", " ")]
	[DataRow("""{ "amount": [1, 2] }""", "amount", "[ ]")]
	[DataRow("""{ "count": [1, 2] }""", "count", "[ ]")]
	[DataRow("""{ "count": 99999999999 }""", "count", "99999999999")]
	[DataRow("""{ "kind": "Purple" }""", "kind", "Purple")]
	[DataRow("""{ "active": "perhaps" }""", "active", "perhaps")]
	[DataRow("""{ "name": { "sl": "Stroj" } }""", "name", "{ }")]
	[DataRow("""{ "sizes": [1, "wide"] }""", "sizes[1]", "wide")]
	[DataRow("""{ "sizes": { "a": 1 } }""", "sizes", "{ }")]
	[DataRow("""{ "part": "P-1" }""", "part", "P-1")]
	[DataRow("""{ "part": { "mass": "heavy" } }""", "part.mass", "heavy")]
	[DataRow("""{ "parts": [{ "mass": 1 }, { "mass": "heavy" }] }""", "parts[1].mass", "heavy")]
	[DataRow("""{ "parts": ["P-1"] }""", "parts[0]", "P-1")]
	[DataRow("""{ "settings": [{ "speed": 1 }] }""", "settings", "[ ]")]
	[DataRow("""{ "counters": { "good": "many" } }""", "counters.good", "many")]
	public async Task AValueThatCannotBeReadIsRefusedByName(string body, string field, string value)
	{
		var refusal = await Assert.ThrowsExceptionAsync<ValidationException>(async () => await Map(body));

		StringAssert.Contains(refusal.Message, $"'{field}'");
		StringAssert.Contains(refusal.Message, $"'{value}'");
	}

	/// <summary>What is written as the field holds it arrives, whatever the case of the names.</summary>
	[TestMethod]
	public async Task WhatCanBeReadArrives()
	{
		var dto = await Map("""
			{ "at": "2026-12-24T06:00:00+01:00", "day": "2026-12-24", "starts": "06:00:00", "amount": 0, "count": "7", "kind": "blue",
			  "active": false, "name": "", "sizes": [1, 2.5], "tags": "one", "part": { "mass": 0 }, "parts": [{ "mass": 1 }, { }],
			  "settings": { "speed": 0, "name": "Line 2" }, "counters": { "good": 3 }, "codes": ["A", "B"], "limits": { "low": 1 }, "anything": "text" }
			""");

		Assert.AreEqual(new DateTimeOffset(2026, 12, 24, 6, 0, 0, TimeSpan.FromHours(1)), dto.At);
		Assert.AreEqual(new DateOnly(2026, 12, 24), dto.Day);
		Assert.AreEqual(new TimeOnly(6, 0), dto.Starts);
		Assert.AreEqual(0d, dto.Amount);
		Assert.AreEqual(7, dto.Count);
		Assert.AreEqual(Kind.Blue, dto.Kind);
		Assert.AreEqual(false, dto.Active);
		Assert.AreEqual(string.Empty, dto.Name);
		CollectionAssert.AreEqual(new[] { 1d, 2.5 }, dto.Sizes);
		CollectionAssert.AreEqual(new[] { "one" }, dto.Tags);
		Assert.AreEqual(0d, dto.Part!.Mass);
		Assert.AreEqual(2, dto.Parts!.Count);
		Assert.AreEqual(1d, dto.Parts[0].Mass);
		Assert.IsNull(dto.Parts[1].Mass);
		Assert.AreEqual("Line 2", dto.Settings!["name"]);
		Assert.AreEqual(3, dto.Counters!["good"]);
		CollectionAssert.AreEqual(new[] { "A", "B" }, dto.Codes!.ToArray());
		Assert.AreEqual(1d, dto.Limits!["low"]);
		Assert.AreEqual("text", dto.Anything);
	}

	/// <summary>Left out and sent as null are the same, and neither is refused.</summary>
	[TestMethod]
	[DataRow("""{ "name": "M-1" }""")]
	[DataRow("""{ "name": "M-1", "at": null, "amount": null, "count": null, "kind": null, "sizes": null, "settings": null }""")]
	public async Task WhatWasLeftOutIsMissing(string body)
	{
		var dto = await Map(body);

		Assert.AreEqual("M-1", dto.Name);
		Assert.IsNull(dto.At);
		Assert.IsNull(dto.Amount);
		Assert.IsNull(dto.Count);
		Assert.IsNull(dto.Kind);
		Assert.IsNull(dto.Sizes);
		Assert.IsNull(dto.Settings);
	}

	/// <summary>A name the operation does not know is passed over, as before.</summary>
	[TestMethod]
	public async Task AnUnknownNameIsNotRefused()
	{
		Assert.AreEqual("M-1", (await Map("""{ "name": "M-1", "colour": { "r": 1 } }""")).Name);
	}

	/// <summary>A long value is shortened in the refusal.</summary>
	[TestMethod]
	public async Task ALongValueIsShortened()
	{
		var refusal = await Assert.ThrowsExceptionAsync<ValidationException>(async () => await Map($$"""{ "amount": "{{new string('x', 5000)}}" }"""));

		Assert.IsTrue(refusal.Message.Length < 300, refusal.Message);
	}

	/// <summary>A list where the request has to be an object holds values that no field would get.</summary>
	[TestMethod]
	public async Task ABodyThatIsAListIsRefused()
	{
		await Assert.ThrowsExceptionAsync<ValidationException>(async () => await Map("""[{ "name": "M-1" }]"""));
	}

	/// <summary>A query string writes everything as text, and a list as a repeated name.</summary>
	[TestMethod]
	public async Task AQueryStringIsReadTheSameWay()
	{
		var dto = await Map(null, "?count=7&sizes=1&sizes=2&active=true");

		Assert.AreEqual(7, dto.Count);
		Assert.AreEqual(true, dto.Active);
		CollectionAssert.AreEqual(new[] { 1d, 2d }, dto.Sizes);

		StringAssert.Contains((await Assert.ThrowsExceptionAsync<ValidationException>(async () => await Map(null, "?count=seven"))).Message, "'count'");
	}

	/// <summary>The values of a form arrive as a set of texts for each name.</summary>
	[TestMethod]
	public void AFormValueIsReadAsItsText()
	{
		var dto = Serializer.MergeRequest(new InsertPlanDto(), new Dictionary<string, object?>
		{
			["count"] = new StringValues("7"),
			["sizes"] = new StringValues(["1", "2"])
		});

		Assert.AreEqual(7, dto.Count);
		CollectionAssert.AreEqual(new[] { 1d, 2d }, dto.Sizes);
	}

	/// <summary>A changed value of a patch is read by the service, and refused there by its name.</summary>
	[TestMethod]
	public void AChangeThatCannotBeReadIsRefusedByName()
	{
		var patch = new PatchDto<int> { Id = 1, Properties = new() { ["amount"] = "a lot", ["count"] = "7", ["name"] = null } };

		Assert.AreEqual(7, patch.TryGetProperty<int, int?>("Count"));
		Assert.IsNull(patch.TryGetProperty<int, string>("Name"));

		var refusal = Assert.ThrowsException<ValidationException>(() => patch.TryGetProperty<int, double?>("Amount"));

		StringAssert.Contains(refusal.Message, "'amount'");
		StringAssert.Contains(refusal.Message, "'a lot'");
	}

	/// <summary>Copying between objects of the server passes over what does not fit, as before.</summary>
	[TestMethod]
	public void CopyingInsideTheServerIsNotRefused()
	{
		Assert.IsNull(Serializer.Merge(new InsertPlanDto(), new Dictionary<string, object?> { ["Amount"] = "a lot" }).Amount);
	}

	/// <summary>Reads a body or a query string into the object an operation takes.</summary>
	private static async Task<InsertPlanDto> Map(string? body, string? query = null)
	{
		var http = new DefaultHttpContext();

		if (body is null)
			http.Request.QueryString = new QueryString(query);
		else
			http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));

		var arguments = body is null
			? http.Request.Query.ToDictionary(f => f.Key, f => (object?)(f.Value.Count > 1 ? f.Value.ToList() : f.Value.ToString()))
			: await new JsonFormatter { Context = http }.ParseArguments();

		return Serializer.MergeRequest(new InsertPlanDto(), arguments!);
	}
}

/// <summary>What a plan can be.</summary>
public enum Kind
{
	/// <summary>Blue.</summary>
	Blue = 1
}

/// <summary>A part of a plan.</summary>
internal sealed class PlanPartDto : Dto
{
	public double? Mass { get; set; }
}

/// <summary>A plan with one field of every shape a request can write.</summary>
internal sealed class InsertPlanDto : Dto
{
	public string? Name { get; set; }
	public DateTimeOffset? At { get; set; }
	public DateOnly? Day { get; set; }
	public TimeOnly? Starts { get; set; }
	public double? Amount { get; set; }
	public int? Count { get; set; }
	public Kind? Kind { get; set; }
	public bool? Active { get; set; }
	public double[]? Sizes { get; set; }
	public List<string>? Tags { get; set; }
	public PlanPartDto? Part { get; set; }
	public List<PlanPartDto>? Parts { get; set; }
	public Dictionary<string, object?>? Settings { get; set; }
	public Dictionary<string, int>? Counters { get; set; }
	public IReadOnlyList<string>? Codes { get; set; }
	public IDictionary<string, double>? Limits { get; set; }
	public object? Anything { get; set; }
}
