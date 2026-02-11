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

		JObject jsonData = JObject.FromObject(data);
		JToken hubsResults = jsonData.SelectToken("hubs.results");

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

		JObject jsonData = JObject.FromObject(data);
		JToken projectsResults = jsonData.SelectToken("projects.results");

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

		JObject jsonData = JObject.FromObject(data);
		JArray elementGroups = (JArray)jsonData.SelectToken("elementGroupsByProject.results");

		List<ElementGroup> elementGroupsList = new List<ElementGroup>();
		//Loop through elementGroups
		foreach (var elementGroup in elementGroups.ToList())
		{
			try
			{
				ElementGroup newElementGroup = new ElementGroup();
				newElementGroup.id = elementGroup.SelectToken("id").ToString();
				newElementGroup.name = elementGroup.SelectToken("name").ToString();
				newElementGroup.fileVersionUrn = elementGroup.SelectToken("alternativeIdentifiers.fileVersionUrn").ToString();
				elementGroupsList.Add(newElementGroup);
			}
			catch (Exception ex)
			{
				Console.WriteLine(ex.Message);
			}
		}
		string elementGroupsString = elementGroupsList.Select(eg => $"name: {eg.name}, id: {eg.id}, fileVersionUrn: {eg.fileVersionUrn}").Aggregate((a, b) => $"{a}, {b}");
		return elementGroupsString;
	}

	[McpServerTool, Description("Discover all available element categories in a model and their element counts. Use this first to see what categories exist before querying elements.")]
	public static async Task<string> GetAvailableCategories([Description("ElementGroup id to discover categories for")] string elementGroupId)
	{
		var query = new GraphQLRequest
		{
			Query = @"
			query AvailableCategories ($elementGroupId: ID!) {
			  elementsByElementGroup(elementGroupId: $elementGroupId) {
			    results {
			      properties(filter: {names: [""Revit Category Type Id""]}) {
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
				elementGroupId = elementGroupId
			}
		};

		try
		{
			object data = await Query(query);
			JObject jsonData = JObject.FromObject(data);
			JArray elements = (JArray)jsonData.SelectToken("elementsByElementGroup.results");

			if (elements == null || !elements.Any())
				return "No elements found in this element group.";

			// Count categories
			var categoryCounts = new Dictionary<string, int>();
			foreach (var element in elements)
			{
				JArray properties = (JArray)element.SelectToken("properties.results");
				if (properties != null)
				{
					foreach (var prop in properties)
					{
						string name = prop["name"]?.ToString();
						string value = prop["value"]?.ToString();
						if (name == "Revit Category Type Id" && !string.IsNullOrEmpty(value))
						{
							if (categoryCounts.ContainsKey(value))
								categoryCounts[value]++;
							else
								categoryCounts[value] = 1;
						}
					}
				}
			}

			if (!categoryCounts.Any())
				return "No categories found in this element group.";

			var result = categoryCounts
				.OrderByDescending(kvp => kvp.Value)
				.Select(kvp => $"{kvp.Key}: {kvp.Value} elements")
				.Aggregate((a, b) => $"{a}\n{b}");

			return result;
		}
		catch (Exception ex)
		{
			return $"Error discovering categories: {ex.Message}";
		}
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
				foreach (JToken property in properties.ToList())
				{
					try
					{
						newElement.properties.Add(new Property
						{
							name = property.SelectToken("name").ToString(),
							value = property.SelectToken("value").ToString()
						});
					}
					catch (Exception ex)
					{
						Console.WriteLine(ex.Message);
					}
				}
				elementsList.Add(newElement);
			}
			catch (Exception ex)
			{
				Console.WriteLine(ex.Message);
			}
		}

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
