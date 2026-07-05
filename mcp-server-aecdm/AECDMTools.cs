using ModelContextProtocol.Server;
using System.ComponentModel;
using GraphQL.Client.Http;
using GraphQL.Client.Serializer.Newtonsoft;
using GraphQL;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace mcp_server_aecdm.Tools;

[McpServerToolType]
public static class AECDMTools
{
	private const string BASE_URL = "https://developer.api.autodesk.com/aec/graphql";

	// Verified live 2026-07-05: ~5.5 query points per element with full properties;
	// 100/page stays under the 1,000-point per-query cap.
	private const int PAGE_LIMIT = 100;
	private const int MAX_PAGES = 200;

	// The distinct-values index exposes the category property under this name
	// ("category" returns nothing — verified against the live schema).
	private const string CATEGORY_PROPERTY = "Revit Category Type Id";

	private const string MAIN_MODEL = "Main Model";

	/// <summary>
	/// Send one GraphQL query. Retries once after a token refresh on 401/Unauthorized
	/// and backs off on 429/quota errors. Returns the data object, or a string error.
	/// </summary>
	public static async Task<object> Query(GraphQL.GraphQLRequest query, string regionHeader = null)
	{
		for (int attempt = 0; attempt < 4; attempt++)
		{
			try
			{
				var client = new GraphQLHttpClient(BASE_URL, new NewtonsoftJsonSerializer());
				client.HttpClient.DefaultRequestHeaders.Add("Authorization", "Bearer " + Global.AccessToken);
				if (!String.IsNullOrWhiteSpace(regionHeader))
					client.HttpClient.DefaultRequestHeaders.Add("region", regionHeader);
				var response = await client.SendQueryAsync<object>(query);

				if (response.Data != null) return response.Data;

				string msg = response.Errors?.FirstOrDefault()?.Message ?? "GraphQL returned no data.";
				if (IsAuthError(msg))
				{
					if (!await AuthTools.EnsureFreshToken())
						return "Error: access token expired and refresh failed — run GetToken to re-authenticate.";
					continue;
				}
				if (IsRateLimitError(msg))
				{
					await Task.Delay(TimeSpan.FromSeconds(15 * (attempt + 1)));
					continue;
				}
				return $"Error: {msg}";
			}
			catch (Exception ex) when (IsAuthError(ex.Message))
			{
				if (!await AuthTools.EnsureFreshToken())
					return "Error: access token expired and refresh failed — run GetToken to re-authenticate.";
			}
			catch (Exception ex) when (IsRateLimitError(ex.Message))
			{
				await Task.Delay(TimeSpan.FromSeconds(15 * (attempt + 1)));
			}
			catch (Exception ex)
			{
				return $"Error: {ex.Message}";
			}
		}
		return "Error: query failed after retries (auth or rate limit).";
	}

	private static bool IsAuthError(string msg) =>
		msg != null && (msg.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) || msg.Contains("401"));

	private static bool IsRateLimitError(string msg) =>
		msg != null && (msg.Contains("429") || msg.Contains("TooManyRequests", StringComparison.OrdinalIgnoreCase)
			|| msg.Contains("Too Many", StringComparison.OrdinalIgnoreCase)
			|| msg.Contains("quota", StringComparison.OrdinalIgnoreCase));

	[McpServerTool, Description("Get the ACC hubs from the user")]
	public static async Task<string> GetHubs()
	{
		var query = new GraphQL.GraphQLRequest
		{
			Query = @"
 query {
 hubs {
 pagination {
 cursor
 }
 results {
 id
 name
 }
 }
 }",
		};

		object data = await Query(query);
		if (data is string errorMessage) return $"Error: {errorMessage}";

		JObject jsonData = JObject.FromObject(data);
		JToken hubsResults = jsonData.SelectToken("hubs.results");
		if (hubsResults == null) return "No hubs found.";
		return hubsResults.ToString();
	}

	[McpServerTool, Description("Get the ACC projects from one hub")]
	public static async Task<string> GetProjects([Description("Hub id to query the projects from")] string hubId)
	{
		var query = new GraphQLRequest
		{
			Query = @"
			 query GetProjects ($hubId: ID!) {
			 projects (hubId: $hubId) {
 pagination {
 cursor
 }
 results {
 id
 name
 }
			 }
			 }",
			Variables = new { hubId = hubId }
		};

		object data = await Query(query);
		if (data is string errorMessage) return $"Error: {errorMessage}";

		JObject jsonData = JObject.FromObject(data);
		JToken projectsResults = jsonData.SelectToken("projects.results");
		if (projectsResults == null) return "No projects found for the provided hub.";
		return projectsResults.ToString();
	}

	[McpServerTool, Description("Get the ACC ElementGroups from one project")]
	public static async Task<string> GetElementGroupsByProject([Description("Project id used to query the elemengroups from")] string projectId)
	{
		var elementGroups = new List<string>();
		string cursor = null;
		do
		{
			var query = new GraphQLRequest
			{
				Query = @"
				 query GetElementGroupsByProject ($projectId: ID!, $cursor: String) {
				 elementGroupsByProject(projectId: $projectId, pagination: {cursor: $cursor}) {
				 pagination { cursor }
				 results{
				 id
				 name
								 alternativeIdentifiers{
									 fileVersionUrn
									 }
				 }
				 }
				 }",
				Variables = new { projectId = projectId, cursor = cursor }
			};
			object data = await Query(query);
			if (data is string errorMessage) return $"Error: {errorMessage}";

			JObject jsonData = JObject.FromObject(data);
			JToken node = jsonData.SelectToken("elementGroupsByProject");
			JArray results = (JArray)node?.SelectToken("results");
			if (results == null) break;
			foreach (var eg in results)
			{
				string name = eg.SelectToken("name")?.ToString() ?? "unknown";
				string id = eg.SelectToken("id")?.ToString() ?? "unknown";
				string urn = eg.SelectToken("alternativeIdentifiers.fileVersionUrn")?.ToString() ?? "N/A";
				elementGroups.Add($"name: {name}, id: {id}, fileVersionUrn: {urn}");
			}
			cursor = node?.SelectToken("pagination.cursor")?.ToString();
		} while (!string.IsNullOrEmpty(cursor));

		if (!elementGroups.Any())
			return "No element groups found for this project. The design files may still be processing/indexing in ACC.";
		return string.Join(", ", elementGroups);
	}

	[McpServerTool, Description("List the Revit categories that actually exist in an ElementGroup (design), with true total record counts from the API's distinct-values index. Counts include both Instance and Type records and all design options. Use this before pulling a category, and to validate category spelling.")]
	public static async Task<string> GetAvailableCategories([Description("ElementGroup id to census")] string elementGroupId)
	{
		var (census, error) = await FetchCategoryCensus(elementGroupId);
		if (error != null) return $"Error: {error}";

		var model = new JObject();
		var annotation = new JObject();
		foreach (var kv in census.OrderByDescending(kv => kv.Value))
		{
			if (IsModelCategory(kv.Key)) model[kv.Key] = kv.Value;
			else annotation[kv.Key] = kv.Value;
		}
		var result = new JObject
		{
			["note"] = "Counts are total records (instances + types, all design options).",
			["modelCategories"] = model,
			["annotationAndSystemCategories"] = annotation
		};
		return result.ToString(Formatting.Indented);
	}

	[McpServerTool, Description(@"Get ALL elements of one Revit category from an ElementGroup (design). Follows API pagination until the category is complete — no 50-element page cap. All measured values are converted to imperial and explicitly labeled (ft / SF / CF / in); unconverted values keep their source unit label. Instance records are joined to their Type records: each instance carries a typeProperties object with family/type-level data (Width, Function, Assembly Code, Rough Width/Height, etc.). By default only Main Model elements are returned — Revit design-option alternates are excluded and reported by name; pass includeDesignOptions=true to include them. An unknown or misspelled category fails loudly with the model's real category census.
Standard Wardcraft takeoff categories: Walls, Floors, Roofs, Ceilings, Structural Framing, Structural Columns, Structural Foundations, Doors, Windows, Rooms, Stairs, Railings, Casework (kitchen/bath cabinets), Generic Models (shelving, cabinet doors, vanity tops, exterior trim), Specialty Equipment (appliances), Furniture, Plumbing Fixtures, Mechanical Equipment, Electrical Equipment (panel), Electrical Fixtures (receptacles), Lighting Fixtures, Lighting Devices (switches), Ducts, Wires. Use GetAvailableCategories for the model's full census.")]
	public static async Task<string> GetElementsByElementGroupWithCategoryFilter(
		[Description("ElementGroup id used to query the elements from")] string elementGroupId,
		[Description("Revit category display name, e.g. 'Walls', 'Structural Framing', 'Lighting Devices'")] string category,
		[Description("Include Revit design-option alternates (default false = Main Model elements only)")] bool includeDesignOptions = false)
	{
		// --- Fail loud on unknown categories: check against the model's real census ---
		var (census, censusError) = await FetchCategoryCensus(elementGroupId);
		string canonicalCategory = category;
		int? expectedTotal = null;
		if (censusError == null)
		{
			var match = census.Keys.FirstOrDefault(k => string.Equals(k, category, StringComparison.OrdinalIgnoreCase));
			if (match == null)
			{
				var known = string.Join(", ", census.Where(kv => IsModelCategory(kv.Key))
					.OrderByDescending(kv => kv.Value)
					.Select(kv => $"{kv.Key} ({kv.Value})"));
				return $"Error: category '{category}' does not exist in this model. Model categories present (record counts): {known}. Annotation/system categories were omitted — use GetAvailableCategories for the full census.";
			}
			canonicalCategory = match;
			expectedTotal = census[match];
		}

		// --- Pull every page ---
		string rsql = $"'property.name.category'=='{canonicalCategory.Replace("'", "")}'";
		var (rawElements, pages, fetchError) = await FetchAllElements(elementGroupId, rsql);
		if (fetchError != null) return $"Error: {fetchError}";
		if (!rawElements.Any())
			return $"No elements found for category '{canonicalCategory}'" +
				(expectedTotal.HasValue ? $" despite the census reporting {expectedTotal} records — the data may still be indexing." : ".");

		// --- Shape records: convert units, split instances/types ---
		var instances = new List<ShapedElement>();
		var types = new Dictionary<string, ShapedElement>();
		foreach (var raw in rawElements)
		{
			var shaped = ShapeElement(raw);
			if (shaped == null) continue;
			if (string.Equals(shaped.Context, "Type", StringComparison.OrdinalIgnoreCase))
				types[shaped.JoinKey] = shaped;
			else
				instances.Add(shaped);
		}

		// --- Design option filter (default: Main Model only) ---
		var excludedByOption = new Dictionary<string, int>();
		if (!includeDesignOptions)
		{
			var kept = new List<ShapedElement>();
			foreach (var inst in instances)
			{
				if (string.IsNullOrEmpty(inst.DesignOption) || inst.DesignOption == MAIN_MODEL)
					kept.Add(inst);
				else
					excludedByOption[inst.DesignOption] = excludedByOption.GetValueOrDefault(inst.DesignOption) + 1;
			}
			instances = kept;
		}

		// --- Join type properties onto instances ---
		var typesMatched = new HashSet<string>();
		var elementsOut = new JArray();
		foreach (var inst in instances)
		{
			var o = new JObject
			{
				["name"] = inst.Name,
				["id"] = inst.Id,
				["revitElementId"] = inst.RevitElementId,
				["familyName"] = inst.FamilyName,
				["properties"] = inst.Properties
			};
			if (includeDesignOptions && !string.IsNullOrEmpty(inst.DesignOption) && inst.DesignOption != MAIN_MODEL)
				o["designOption"] = inst.DesignOption;
			if (types.TryGetValue(inst.JoinKey, out var type))
			{
				o["typeProperties"] = type.Properties;
				typesMatched.Add(inst.JoinKey);
			}
			elementsOut.Add(o);
		}

		var typesWithNoInstances = types.Where(kv => !typesMatched.Contains(kv.Key))
			.Select(kv => kv.Value.Name).OrderBy(n => n).ToList();

		var result = new JObject
		{
			["category"] = canonicalCategory,
			["censusTotalRecords"] = expectedTotal.HasValue ? expectedTotal.Value : (JToken)"census unavailable",
			["fetchedRecords"] = rawElements.Count(),
			["pages"] = pages,
			["instances"] = instances.Count,
			["types"] = types.Count,
			["excludedDesignOptionInstances"] = JObject.FromObject(excludedByOption),
			["units"] = "imperial — converted from metric source values and labeled per value (ft / SF / CF / in); unlabeled values are text or counts",
			["typesWithNoPlacedInstances"] = new JArray(typesWithNoInstances),
			["elements"] = elementsOut
		};
		return result.ToString(Formatting.None);
	}

	// ============================== helpers ==============================

	private sealed class ShapedElement
	{
		public string Id;
		public string Name;
		public string FamilyName;
		public string ElementName;
		public string Context;
		public string DesignOption;
		public string RevitElementId;
		public JObject Properties;
		public string JoinKey => $"{FamilyName}|{ElementName}";
	}

	/// <summary>Fetch every page of an elements query, following the cursor until exhausted.</summary>
	private static async Task<(JArray elements, int pages, string error)> FetchAllElements(string elementGroupId, string rsqlFilter)
	{
		var all = new JArray();
		string cursor = null;
		int pages = 0;
		do
		{
			var request = new GraphQLRequest
			{
				Query = @"
				query GetElements ($elementGroupId: ID!, $filter: String!, $cursor: String, $limit: Int) {
				 elementsByElementGroup(elementGroupId: $elementGroupId, filter: {query: $filter}, pagination: {cursor: $cursor, limit: $limit}) {
				 pagination { cursor }
				 results {
				 id
				 name
				 properties {
				 results {
				 name
				 value
				 definition { units { name } specification }
				 }
				 }
				 }
				 }
				}",
				Variables = new { elementGroupId, filter = rsqlFilter, cursor, limit = PAGE_LIMIT }
			};
			object data = await Query(request);
			if (data is string err) return (all, pages, err);

			JToken node = JObject.FromObject(data).SelectToken("elementsByElementGroup");
			if (node == null) return (all, pages, "Unexpected response shape from elementsByElementGroup.");
			var results = (JArray)node.SelectToken("results");
			if (results != null)
				foreach (var r in results) all.Add(r);
			cursor = node.SelectToken("pagination.cursor")?.ToString();
			pages++;
		} while (!string.IsNullOrEmpty(cursor) && pages < MAX_PAGES);
		return (all, pages, null);
	}

	/// <summary>Category census via the distinct-values index (property name verified live).</summary>
	private static async Task<(Dictionary<string, int> census, string error)> FetchCategoryCensus(string elementGroupId)
	{
		var request = new GraphQLRequest
		{
			Query = @"
			query GetCategoryCensus ($elementGroupId: ID!) {
			 distinctPropertyValuesInElementGroupByName(elementGroupId: $elementGroupId, name: """ + CATEGORY_PROPERTY + @""") {
			 results {
			 values { value count }
			 }
			 }
			}",
			Variables = new { elementGroupId }
		};
		object data = await Query(request);
		if (data is string err) return (null, err);

		var census = new Dictionary<string, int>();
		var results = (JArray)JObject.FromObject(data).SelectToken("distinctPropertyValuesInElementGroupByName.results");
		if (results == null) return (null, "Unexpected response shape from distinct-values query.");
		foreach (var r in results)
		{
			var values = (JArray)r.SelectToken("values");
			if (values == null) continue;
			foreach (var v in values)
			{
				string name = v.SelectToken("value")?.ToString();
				if (string.IsNullOrEmpty(name)) continue;
				census[name] = v.SelectToken("count")?.Value<int>() ?? 0;
			}
		}
		return (census, null);
	}

	/// <summary>Convert one property value to imperial with an explicit unit label. Returns null for empty values.</summary>
	private static string ShapePropertyValue(JToken prop)
	{
		JToken valueTok = prop["value"];
		if (valueTok == null || valueTok.Type == JTokenType.Null) return null;
		string rawText = valueTok.ToString();
		if (string.IsNullOrWhiteSpace(rawText)) return null;

		string units = prop.SelectToken("definition.units.name")?.ToString();
		if (!string.IsNullOrEmpty(units) && double.TryParse(rawText, out double v))
		{
			switch (units)
			{
				case "Meters": return $"{Math.Round(v * 3.280839895, 4)} ft";
				case "Square meters": return $"{Math.Round(v * 10.76391042, 2)} SF";
				case "Cubic meters": return $"{Math.Round(v * 35.31466672, 3)} CF";
				case "Millimeters": return $"{Math.Round(v / 25.4, 3)} in";
				case "Centimeters": return $"{Math.Round(v / 2.54, 3)} in";
				default: return $"{rawText} {units}"; // Degrees, electrical units, etc. — labeled as-is
			}
		}
		return rawText;
	}

	/// <summary>Shape one raw element: extract identity fields, convert property values, drop empties.</summary>
	private static ShapedElement ShapeElement(JToken raw)
	{
		try
		{
			var shaped = new ShapedElement
			{
				Id = raw.SelectToken("id")?.ToString(),
				Name = raw.SelectToken("name")?.ToString(),
				Properties = new JObject()
			};
			var props = (JArray)raw.SelectToken("properties.results");
			if (props != null)
			{
				foreach (var p in props)
				{
					string name = p.SelectToken("name")?.ToString();
					if (string.IsNullOrEmpty(name)) continue;
					switch (name)
					{
						case "Element Context": shaped.Context = p.SelectToken("value")?.ToString(); continue;
						case "Family Name": shaped.FamilyName = p.SelectToken("value")?.ToString(); continue;
						case "Element Name": shaped.ElementName = p.SelectToken("value")?.ToString(); continue;
						case "Design Option": shaped.DesignOption = p.SelectToken("value")?.ToString(); continue;
						case "Revit Element ID": shaped.RevitElementId = p.SelectToken("value")?.ToString(); continue;
						case "Revit Category Type Id": continue; // redundant — caller asked for the category
					}
					string shapedValue = ShapePropertyValue(p);
					if (shapedValue != null) shaped.Properties[name] = shapedValue;
				}
			}
			return shaped;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>Heuristic split between model categories and annotation/system noise for category listings.</summary>
	private static bool IsModelCategory(string category)
	{
		if (string.IsNullOrEmpty(category)) return false;
		if (category.StartsWith("Analytical", StringComparison.OrdinalIgnoreCase)) return false;
		if (category.EndsWith("Tags", StringComparison.OrdinalIgnoreCase)) return false;
		if (category.Contains("Load Schedules", StringComparison.OrdinalIgnoreCase)) return false;
		if (category.Contains("Load Classification", StringComparison.OrdinalIgnoreCase)) return false;
		return !NonModelCategories.Contains(category);
	}

	private static readonly HashSet<string> NonModelCategories = new(StringComparer.OrdinalIgnoreCase)
	{
		"Lines", "<Sketch>", "Text Notes", "Detail Items", "Views", "Sun Path", "Viewports",
		"Title Blocks", "Reference Planes", "Work Plane Grid", "Center line", "Detail Groups",
		"Materials", "Material Assets", "Constraints", "Space Type Settings", "Legend Components",
		"Schedules", "Sheets", "Dimensions", "Grids", "Levels", "Cameras", "Elevation Marks",
		"Section Marks", "Callout Heads", "View Titles", "Filled region", "Masking Region",
		"Revision Clouds", "Color Fill Legends", "Model Groups", "Raster Images", "Guide Grid",
		"Plan Region", "Scope Boxes", "Matchline", "Object Styles", "Project Information",
		"Primary Contours", "Render Regions", "HVAC Zones", "Duct Systems", "Piping Systems",
		"Electrical Circuits", "Switch System", "Automatic Sketch Dimensions", "Curves",
		"Internal Origin", "Survey Point", "Project Base Point", "Location Data", "Pipe Segments",
		"Structural Load Cases", "Structural Internal Loads", "Path of Travel Lines"
	};
}
