# AECDM MCP Server — Tool Interface Contract

**This file is the contract the Wardcraft pricing/takeoff skill depends on.**
The skill only needs updating if THIS interface changes — tool names, parameters,
or the JSON output shapes below. Internal refactors, bug fixes, and upstream
merges that leave this interface intact require no skill changes.

Server: `mcp-server-aecdm` (C#/.NET 8, stdio). Registered in Claude Code as `aecdm`.
Branch of record: `wardcraft-mods` on https://github.com/zbanner-wq/wardcraft-aecdm-mcp

---

## Tools (8)

### 1. `GetToken`
Get/refresh the Autodesk OAuth token (PKCE; cached at `~/.autodesk/token_cache.json`,
silent refresh when a refresh token is valid, otherwise opens a browser login).
- **Parameters:** none
- **Returns:** status string (e.g. `"Token refreshed successfully"`)

### 2. `GetHubs`
Get the ACC hubs the user can see.
- **Parameters:** none
- **Returns:** JSON array of `{ id, name }` (hub id is a `urn:adsk.ace:prod.scope:...`)

### 3. `GetProjects`
Get the ACC projects in one hub.
- **Parameters:** `hubId` (string, required)
- **Returns:** JSON array of `{ id, name }` (project id is a `urn:adsk.workspace:prod.project:...`)

### 4. `GetElementGroupsByProject`
Get the ElementGroups (published Revit models) in one project. Paginated internally.
- **Parameters:** `projectId` (string, required)
- **Returns:** text lines of `name: <file>.rvt, id: <elementGroupId>, fileVersionUrn: <urn>`

### 5. `GetAvailableCategories`
Census of the Revit categories that actually exist in an ElementGroup, with true
total record counts from the API's distinct-values index. Use before pulling a
category and to validate spelling.
- **Parameters:** `elementGroupId` (string, required)
- **Returns:** JSON:
  ```json
  {
    "note": "Counts are total records (instances + types, all design options).",
    "modelCategories":               { "<Category>": <recordCount>, ... },
    "annotationAndSystemCategories": { "<Category>": <recordCount>, ... }
  }
  ```
- **Caveat:** counts are RECORDS (instances + type definitions + design-option
  alternates), not placed instances — expect census ≥ instance count.

### 6. `GetElementsByElementGroupWithCategoryFilter`  ← the workhorse
Get ALL elements of one Revit category. Follows API pagination until complete
(no 50-element cap). Measured values converted to imperial and labeled per value
(`ft` / `SF` / `CF` / `in`); unconverted values keep their source unit label.
Instances are joined to their Type records. Default is Main-Model-only.
Unknown/misspelled category fails loudly with the model's real census.
- **Parameters:**
  | name | type | required | meaning |
  |---|---|---|---|
  | `elementGroupId` | string | yes | model to query |
  | `category` | string | yes | Revit category display name, case-insensitive (e.g. `Walls`, `Structural Framing`, `Lighting Devices`) |
  | `includeDesignOptions` | bool | no (default `false`) | `false` = Main Model only, alternates excluded and tallied; `true` = include alternates, each tagged with `designOption` |
- **Returns:** JSON:
  ```json
  {
    "category": "<canonical name>",
    "censusTotalRecords": <int | "census unavailable">,
    "fetchedRecords": <int>,
    "pages": <int>,
    "instances": <int>,
    "types": <int>,
    "excludedDesignOptionInstances": { "<option name>": <count>, ... },
    "units": "imperial — converted from metric source values and labeled per value (ft / SF / CF / in); unlabeled values are text or counts",
    "typesWithNoPlacedInstances": [ "<type name>", ... ],
    "elements": [
      {
        "name": "...",
        "id": "...",
        "revitElementId": "...",
        "familyName": "...",
        "properties":     { "<Property>": "<value>", ... },
        "typeProperties": { "<Property>": "<value>", ... }
      }
    ]
  }
  ```
  Notes: `typeProperties` present only when the instance's type record was found
  (join key = `FamilyName|ElementName`). `designOption` appears on elements only
  when `includeDesignOptions=true` and the element is an alternate. Error cases
  return a plain `"Error: ..."` string, not JSON.

### 7. `HighLightElements`
Highlight elements in the Autodesk Viewer (needs an open viewer websocket).
- **Parameters:** `externalIds` (string[], required)
- **Returns:** status string

### 8. `RenderModel`
Render one model with Autodesk Viewer.
- **Parameters:** `fileVersionUrn` (string, required — from `GetElementGroupsByProject`)
- **Returns:** HTML page (string)

---

## Standard Wardcraft takeoff categories (as documented in the tool description)

Walls, Floors, Roofs, Ceilings, Structural Framing, Structural Columns,
Structural Foundations, Doors, Windows, Rooms, Stairs, Railings,
Casework (kitchen/bath cabinets), Generic Models (shelving, cabinet doors,
vanity tops, exterior trim), Specialty Equipment (appliances), Furniture,
Plumbing Fixtures, Mechanical Equipment, Electrical Equipment (panel),
Electrical Fixtures (receptacles), Lighting Fixtures, Lighting Devices (switches),
Ducts, Wires.

## Operational notes for skill authors

- **Call `GetToken` first** in any session; the server also self-refreshes
  mid-pull on 401s, but starting fresh avoids a wasted retry.
- **Takeoff runs never pass `includeDesignOptions=true`** (pinned in
  wardcraft-app `docs/TAKEOFF_FORMULA_SPEC.md` §3).
- Derivation formulas (studs, plates, waste factors) are NOT this server's
  job — they live in `TAKEOFF_FORMULA_SPEC.md` in the wardcraft-app repo.
- Rate limits: ~300 points/min; the server retries with backoff on 429s.
