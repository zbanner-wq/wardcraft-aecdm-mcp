using ModelContextProtocol.Server;
using System.ComponentModel;
using GraphQL.Client.Http;
using GraphQL.Client.Serializer.Newtonsoft;
using GraphQL;
using Newtonsoft.Json.Linq;

namespace mcp_server_aecdm.Tools;

[McpServerToolType]
public static class AECDMTools
{
	private const string BASE_URL = "https://developer.api.autodesk.com/aec/graphql";

	public static async Task<object> Query(GraphQL.GraphQLRequest query, string regionHeader = null)
	{
		var client = new GraphQLHttpClient(BASE_URL, new NewtonsoftJsonSerializer());
		client.HttpClient.DefaultRequestHeaders.Add("Authorization", "Bearer " + Global.AccessToken);
		if (!String.IsNullOrWhiteSpace(regionHeader))
			client.HttpClient.DefaultRequestHeaders.Add("region", regionHeader);
		var response = await client.SendQueryAsync<object>(query);

		if (response.Data == null) return response.Errors[0].Message;
		return response.Data;
	}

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

		// Handle error case: Query returns a string when there's an error
		if (data is string errorMessage)
			return $"Error: {errorMessage}";

		JObject jsonData = JObject.FromObject(data);
		JToken hubsResults = jsonData.SelectToken("hubs.results");

		if (hubsResults == null)
			return "No hubs found.";

		return hubsResults.ToString();
	}

	[McpServerTool, Description("Get the ACC projects from one hub")]
	public static async Task<string> GetProjects([Description("Hub id to query the projects from")]string hubId)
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
			Variables = new
			{
				hubId = hubId
			}
		};

		object data = await Query(query);

		// Handle error case: Query returns a string when there's an error
		if (data is string errorMessage)
			return $"Error: {errorMessage}";

		JObject jsonData = JObject.FromObject(data);
		JToken projectsResults = jsonData.SelectToken("projects.results");

		if (projectsResults == null)
			return "No projects found for the provided hub.";

		return projectsResults.ToString();
	}

	[McpServerTool, Description("Get the ACC ElementGroups from one project")]
	public static async Task<string> GetElementGroupsByProject([Description("Project id used to query the elemengroups from")]string projectId)
	{
		var query = new GraphQLRequest
		{
			Query = @"
			 query GetElementGroupsByProject ($projectId: ID!) {
			 elementGroupsByProject(projectId: $projectId) {
			 results{
			 id
			 name
								 alternativeIdentifiers{
									 fileVersionUrn
									 }
			 }
			 }
			 }",
			Variables = new
			{
				projectId = projectId
			}
		};
		object data = await Query(query);

		// Handle error case: Query returns a string when there's an error
		if (data is string errorMessage)
			return $"Error: {errorMessage}";

		JObject jsonData = JObject.FromObject(data);
		JArray elementGroups = (JArray)jsonData.SelectToken("elementGroupsByProject.results");

		if (elementGroups == null || !elementGroups.Any())
			return "No element groups found for this project. The design files may still be processing/indexing in ACC.";

		List<ElementGroup> elementGroupsList = new List<ElementGroup>();
		//Loop through elementGroups
		foreach (var elementGroup in elementGroups.ToList())
		{
			try
			{
				ElementGroup newElementGroup = new ElementGroup();
				newElementGroup.id = elementGroup.SelectToken("id").ToString();
				newElementGroup.name = elementGroup.SelectToken("name").ToString();
				newElementGroup.fileVersionUrn = elementGroup.SelectToken("alternativeIdentifiers.fileVersionUrn")?.ToString() ?? "N/A";
				elementGroupsList.Add(newElementGroup);
			}
			catch (Exception ex)
			{
				Console.WriteLine(ex.Message);
			}
		}

		if (!elementGroupsList.Any())
			return "Element groups found but could not parse them.";

		string elementGroupsString = elementGroupsList.Select(eg => $"name: {eg.name}, id: {eg.id}, fileVersionUrn: {eg.fileVersionUrn}").Aggregate((a, b) => $"{a}, {b}");
		return elementGroupsString;
	}

	[McpServerTool, Description("Get the Elements from the ElementGroup using a category filter. Any valid Revit category name is accepted. Common categories include: Walls, Windows, Floors, Doors, Furniture, Ceilings, Electrical Equipment, Roofs, Stairs, Railings, Ramps, Structural Framing, Structural Columns, Structural Foundations, Columns, Generic Models, Curtain Panels, Curtain Wall Mullions, Plumbing Fixtures, Pipes, Pipe Fittings, Pipe Accessories, Mechanical Equipment, Ducts, Duct Fittings, Duct Accessories, Air Terminals, Flex Ducts, Electrical Fixtures, Lighting Fixtures, Cable Trays, Conduits, Rooms, Spaces, Areas, Topography, Parking, Site, Mass, Specialty Equipment. Use GetAvailableCategories first to see what exists in the model.")]
	public static async Task<string> GetElementsByElementGroupWithCategoryFilter([Description("ElementGroup id used to query the elements from")] string elementGroupId, [Description("Category name to be used as filter. Use any valid Revit category display name (e.g., 'Walls', 'Structural Framing', 'Plumbing Fixtures', 'Ducts', 'Rooms', 'Roofs'). Use GetAvailableCategories to discover valid categories for a specific model.")] string category)
	{
		var query = new GraphQLRequest
		{
			Query = @"
			query GetElementsByElementGroupWithFilter ($elementGroupId: ID!, $filter: String!) {
			 elementsByElementGroup(elementGroupId: $elementGroupId, filter: {query:$filter}) {
			 results{
			 id
			 name
			 properties {
			 results {
			 name
			 value
			 }
			 }
			 }
			 }
			}",
			Variables = new
			{
				elementGroupId = elementGroupId,
				filter = $"'property.name.category'=='{category}'"
			}
		};
		object data = await Query(query);

		// Handle error case: Query returns a string when there's an error
		if (data is string errorMessage)
			return $"Error: {errorMessage}";

		JObject jsonData = JObject.FromObject(data);
		JArray elements = (JArray)jsonData.SelectToken("elementsByElementGroup.results");

		if (elements == null || !elements.Any())
			return $"No elements found for category '{category}' in this element group.";

		List<Element> elementsList = new List<Element>();
		//Loop through elements
		foreach (var element in elements.ToList())
		{
			try
			{
				Element newElement = new Element();
				newElement.id = element.SelectToken("id").ToString();
				newElement.name = element.SelectToken("name").ToString();
				newElement.properties = new List<Property>();
				JArray properties = (JArray)element.SelectToken("properties.results");
				if (properties != null)
				{
					foreach (JToken property in properties.ToList())
					{
						try
						{
							newElement.properties.Add(new Property
							{
								name = property.SelectToken("name")?.ToString() ?? "unknown",
								value = property.SelectToken("value")?.ToString() ?? ""
							});
						}
						catch (Exception ex)
						{
							Console.WriteLine(ex.Message);
						}
					}
				}
				elementsList.Add(newElement);
			}
			catch (Exception ex)
			{
				Console.WriteLine(ex.Message);
			}
		}

		if (!elementsList.Any())
			return $"Elements found for category '{category}' but could not parse them.";

		string elementsString = elementsList.Select(el => $"name: {el.name}, id: {el.id}, {el.properties.Select(p => $"{p.name}:{p.value}").Aggregate((a, b) => $"{a}, {b}")}").Aggregate((a, b) => $"{a}, {b}");
		return elementsString;
	}
}

internal class ElementGroup
{
	internal string id { get; set; }
	internal string name { get; set; }
	internal string fileVersionUrn { get; set; }

	public override string ToString()
	{
		return $"id: {id}, name: {name}, fileVersionUrn: {fileVersionUrn}";
	}
}

internal class Element
{
	internal string id { get; set; }
	internal string name { get; set; }
	internal List<Property> properties { get; set; }

	public override string ToString()
	{
		return $"id: {id}, name: {name}, properties: {
			properties.Select(p => $"name: {p.name}, value: {p.value}").Aggregate((a, b) => $"{a}, {b}")}";
	}
}

internal class Property
{
	internal string name { get; set; }
	internal string value { get; set; }
	public override string ToString()
	{
		return $"name: {name}, value: {value}";
	}
}
