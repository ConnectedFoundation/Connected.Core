using Connected.Services;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Connected.Net.Tests.Rest;

/// <summary>
/// The model's comments are published as the description of an API built on it. They may carry nothing only the team
/// understands.
/// </summary>
[TestClass]
public sealed class PublishedCommentTests
{
	/// <summary>No published comment carries a ticket, question or board number, a date of a decision or an internal term.</summary>
	[TestMethod]
	public void PublishedCommentsCarryNoInternalTerms()
	{
		var path = Path.ChangeExtension(typeof(IDto).Assembly.Location, ".xml");

		Assert.IsTrue(File.Exists(path), $"{path} is missing: the model no longer writes its comment file.");

		var members = XDocument.Load(path).Descendants("member").ToList();
		var bad = members.Select(f => (Name: (string?)f.Attribute("name"), Match: Regex.Match(f.Value, @"\b(RA|PUL|IM|TD|URS|Q|D)-K?\d+|#\d{2,}|\b(product owner|foreman)\b|\b20\d\d-\d\d-\d\d\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
			.Where(f => f.Match.Success).Select(f => $"{f.Name}: {f.Match.Value}").ToList();

		Assert.IsTrue(members.Count > 100, "the comment file is the model's");
		Assert.AreEqual(0, bad.Count, string.Join(Environment.NewLine, bad));
	}
}
