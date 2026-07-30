/// <summary>
/// MCP Schema Rewriting Proxy for a Copilot Studio Custom Connector.
///
/// tools/list (response) transforms:
///   1. Every "array of objects" parameter on EVERY tool is collapsed into a
///      single string parameter (the LLM supplies a JSON-encoded array).
///      Copilot Studio custom connectors don't reliably support arrays of objects
///      as tool inputs, so this makes such tools usable while leaving every other
///      argument exactly as the MCP server declared it.
///   2. For every cell schema (properties has both columnId and value), "value"
///      is replaced with stringValue / booleanValue / intValue / floatValue, and
///      dropped from "required".
///
/// tools/call (request) transform:
///   3. Any argument the LLM sent as a JSON-encoded array string (starting with
///      '[') is parsed back into a real array before forwarding, so the MCP server
///      receives the structured value it expects. This reverses (1).
///   4. Whichever typed field is set is collapsed back into a single "value", the
///      typed fields are stripped, and any cell left with a columnId but no value
///      is dropped (a valueless cell triggers Smartsheet error 1012).
///
/// No tools are filtered and no arguments are hidden, removed, or injected —
/// every tool is exposed as-is aside from the array flattening and cell-value
/// splitting.
///
/// The proxy sets Accept: application/json on tools/list requests so the MCP
/// server responds with plain JSON rather than Server-Sent Events.
///
/// Only System / System.Collections.Generic / System.Linq / System.Text /
/// System.Net.Http(.Headers) / Newtonsoft.Json(.Linq) are used, all on the
/// supported .NET Standard 2.0 namespace list for custom connectors.
/// </summary>
public class Script : ScriptBase
{
    private static readonly string[] SyntheticValueKeys =
        new[] { "stringValue", "booleanValue", "intValue", "floatValue" };

    public override async Task<HttpResponseMessage> ExecuteAsync()
    {
        // Read + parse the JSON-RPC request once. ReadAsStringAsync buffers the
        // content, so forwarding the same request afterwards still sends a body.
        JObject requestJson = null;
        string method = null;

        if (this.Context.Request.Content != null)
        {
            var requestBody = await this.Context.Request.Content
                .ReadAsStringAsync().ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(requestBody))
            {
                try
                {
                    requestJson = JObject.Parse(requestBody);
                    method = requestJson["method"]?.ToString();
                }
                catch
                {
                    // Not JSON-RPC we recognize — just forward it.
                }
            }
        }

        if (method == "tools/list")
        {
            return await HandleToolsList().ConfigureAwait(false);
        }

        if (method == "tools/call" && requestJson != null)
        {
            // Reverse the array-of-objects flattening for every tool.
            bool changed = UnwrapJsonStringArguments(requestJson);

            // Collapse typed cell fields back into "value" and drop empty cells.
            if (requestJson["params"] is JObject prms2 && prms2["arguments"] != null)
            {
                CollapseSyntheticValuesRecursive(prms2["arguments"]);
                changed = true;
            }

            if (changed)
            {
                this.Context.Request.Content =
                    CreateJsonContent(requestJson.ToString(Newtonsoft.Json.Formatting.None));
            }
        }

        return await this.Context.SendAsync(this.Context.Request, this.CancellationToken)
            .ConfigureAwait(false);
    }

    // =====================================================================
    // tools/call — request rewriting
    // =====================================================================

    /// <summary>
    /// Recursively converts any argument the LLM supplied as a JSON-encoded
    /// array string (starting with '[') back into a real array. Returns true
    /// if anything was converted.
    /// </summary>
    private bool UnwrapJsonStringArguments(JObject requestJson)
    {
        if (requestJson?["params"] is JObject prms && prms["arguments"] != null)
        {
            return UnwrapJsonStrings(prms["arguments"]);
        }
        return false;
    }

    private bool UnwrapJsonStrings(JToken token)
    {
        bool changed = false;

        if (token is JObject obj)
        {
            foreach (var prop in obj.Properties().ToList())
            {
                if (prop.Value != null && prop.Value.Type == JTokenType.String)
                {
                    var parsed = TryParseJsonContainer(prop.Value.Value<string>());
                    if (parsed != null)
                    {
                        prop.Value = parsed;
                        changed = true;
                        UnwrapJsonStrings(parsed); // handle nested encoded strings
                    }
                }
                else
                {
                    changed |= UnwrapJsonStrings(prop.Value);
                }
            }
        }
        else if (token is JArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                var element = arr[i];
                if (element != null && element.Type == JTokenType.String)
                {
                    var parsed = TryParseJsonContainer(element.Value<string>());
                    if (parsed != null)
                    {
                        arr[i] = parsed;
                        changed = true;
                        UnwrapJsonStrings(parsed);
                    }
                }
                else
                {
                    changed |= UnwrapJsonStrings(element);
                }
            }
        }

        return changed;
    }

    /// <summary>
    /// Parses a string only if it holds a JSON array, since the flattening (step 1)
    /// only converts array-of-objects parameters to strings. Plain strings and
    /// strings containing JSON objects are left untouched.
    /// </summary>
    private JToken TryParseJsonContainer(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] != '[')
        {
            return null;
        }

        try
        {
            var parsed = JToken.Parse(value);
            if (parsed is JArray)
            {
                return parsed;
            }
        }
        catch
        {
            // Not valid JSON — leave the string as-is.
        }

        return null;
    }

    // =====================================================================
    // tools/list — response rewriting
    // =====================================================================

    private async Task<HttpResponseMessage> HandleToolsList()
    {
        this.Context.Request.Headers.Accept.Clear();
        this.Context.Request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));

        var upstream = await this.Context.SendAsync(this.Context.Request, this.CancellationToken)
            .ConfigureAwait(false);

        if (!upstream.IsSuccessStatusCode || upstream.Content == null)
        {
            return upstream;
        }

        var body = await upstream.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return upstream;
        }

        var newJson = TransformJson(body);
        if (newJson != null)
        {
            upstream.Content = CreateJsonContent(newJson);
        }

        return upstream;
    }

    private string TransformJson(string body)
    {
        JObject json;
        try
        {
            json = JObject.Parse(body);
        }
        catch
        {
            return null;
        }

        return TryFilterMessage(json)
            ? json.ToString(Newtonsoft.Json.Formatting.None)
            : null;
    }

    private bool TryFilterMessage(JObject message)
    {
        if (message["result"] is JObject result && result["tools"] is JArray tools)
        {
            FlattenObjectArraysForAllTools(tools);
            SplitValueIntoTypedFieldsRecursive(tools);
            return true;
        }

        return false;
    }

    // ---- GENERIC array-of-objects -> string flattening ----

    private void FlattenObjectArraysForAllTools(JArray tools)
    {
        foreach (var tool in tools.OfType<JObject>())
        {
            FlattenObjectArraysToString(tool["inputSchema"]);
            FlattenObjectArraysToString(tool["input_schema"]);
        }
    }

    /// <summary>
    /// Recursively replaces every "array of objects" property in a JSON Schema
    /// with a single string property (JSON-encoded). Arrays of primitives and
    /// single object properties are left untouched.
    /// </summary>
    private void FlattenObjectArraysToString(JToken token)
    {
        if (token is JObject obj)
        {
            if (obj["properties"] is JObject props)
            {
                foreach (var prop in props.Properties().ToList())
                {
                    if (prop.Value is JObject propSchema && IsArrayOfObjects(propSchema))
                    {
                        props[prop.Name] = BuildJsonStringSchema(propSchema);
                    }
                    else
                    {
                        FlattenObjectArraysToString(prop.Value);
                    }
                }
            }

            // Recurse through the usual sub-schema holders for nested lists.
            foreach (var key in new[] { "items", "allOf", "anyOf", "oneOf", "$defs", "definitions" })
            {
                if (obj[key] != null)
                {
                    FlattenObjectArraysToString(obj[key]);
                }
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr.ToList())
            {
                FlattenObjectArraysToString(item);
            }
        }
    }

    private bool IsArrayOfObjects(JObject schema)
    {
        if (!SchemaHasType(schema, "array"))
        {
            return false;
        }

        var items = schema["items"];
        if (items is JObject itemObj)
        {
            return IsObjectSchema(itemObj);
        }
        if (items is JArray itemArr)
        {
            return itemArr.OfType<JObject>().Any(IsObjectSchema);
        }

        return false;
    }

    private bool SchemaHasType(JObject schema, string type)
    {
        var t = schema["type"];
        if (t == null)
        {
            // No explicit type: treat as array only if it has items.
            return type == "array" && schema["items"] != null;
        }
        if (t.Type == JTokenType.String)
        {
            return string.Equals(t.ToString(), type, StringComparison.Ordinal);
        }
        if (t is JArray types)
        {
            return types.Any(x => string.Equals(x?.ToString(), type, StringComparison.Ordinal));
        }
        return false;
    }

    private bool IsObjectSchema(JObject schema)
    {
        if (SchemaHasType(schema, "object"))
        {
            return true;
        }
        if (schema["properties"] != null || schema["$ref"] != null)
        {
            return true;
        }
        foreach (var key in new[] { "allOf", "anyOf", "oneOf" })
        {
            if (schema[key] is JArray arr && arr.OfType<JObject>().Any(s =>
                SchemaHasType(s, "object") || s["properties"] != null || s["$ref"] != null))
            {
                return true;
            }
        }
        return false;
    }

    private JObject BuildJsonStringSchema(JObject originalArraySchema)
    {
        var description = originalArraySchema["description"]?.ToString();

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(description))
        {
            sb.Append(description.Trim());
            if (!description.TrimEnd().EndsWith(".", StringComparison.Ordinal))
            {
                sb.Append('.');
            }
            sb.Append(' ');
        }
        sb.Append("Provide this value as a JSON-encoded array of objects (a string).");

        // Include the inline item shape (if any) so the model knows the fields.
        if (originalArraySchema["items"] is JObject items && items["properties"] is JObject)
        {
            sb.Append(" Each array item must match this JSON schema: ");
            sb.Append(items.ToString(Newtonsoft.Json.Formatting.None));
        }

        return new JObject
        {
            ["type"] = "string",
            ["description"] = sb.ToString()
        };
    }

    // ---- Cell value splitting (tools/list) ----

    private void SplitValueIntoTypedFieldsRecursive(JToken token)
    {
        if (token is JObject obj)
        {
            SplitValueIntoTypedFields(obj);

            foreach (var key in obj.Properties().Select(p => p.Name).ToList())
            {
                SplitValueIntoTypedFieldsRecursive(obj[key]);
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                SplitValueIntoTypedFieldsRecursive(item);
            }
        }
    }

    /// <summary>
    /// Replaces a cell's polymorphic "value" with four single-typed siblings.
    /// A node is a cell when its "properties" declares both columnId and value.
    /// </summary>
    private void SplitValueIntoTypedFields(JObject obj)
    {
        if (!(obj["properties"] is JObject props))
            return;
        if (props["columnId"] == null || props["value"] == null)
            return;

        props.Remove("value");

        props["stringValue"] = new JObject { ["type"] = "string", ["description"] = "Cell value when it is text." };
        props["booleanValue"] = new JObject { ["type"] = "boolean", ["description"] = "Cell value when it is a boolean (true or false)." };
        props["intValue"] = new JObject { ["type"] = "integer", ["description"] = "Cell value when it is a whole number." };
        props["floatValue"] = new JObject { ["type"] = "number", ["description"] = "Cell value when it is a decimal number." };

        if (obj["required"] is JArray req)
        {
            foreach (var r in req.Where(x => x.Type == JTokenType.String && (string)x == "value").ToList())
            {
                r.Remove();
            }
        }
    }

    // ---- Cell value collapsing (tools/call) ----

    /// <summary>
    /// Collapses the first present, non-null typed field into "value" (so false/0
    /// are kept), strips the typed fields, and drops any columnId cell left without
    /// a value.
    /// </summary>
    private void CollapseSyntheticValuesRecursive(JToken token)
    {
        if (token is JObject obj)
        {
            JToken chosen = null;
            foreach (var key in SyntheticValueKeys)
            {
                var t = obj[key];
                if (chosen == null && t != null && t.Type != JTokenType.Null)
                {
                    chosen = t.DeepClone();
                }
            }

            foreach (var key in SyntheticValueKeys)
            {
                obj.Remove(key);
            }

            if (chosen != null)
            {
                obj["value"] = chosen;
            }

            foreach (var key in obj.Properties().Select(p => p.Name).ToList())
            {
                CollapseSyntheticValuesRecursive(obj[key]);
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                CollapseSyntheticValuesRecursive(item);
            }

            foreach (var o in arr.OfType<JObject>().Where(o => o["columnId"] != null && o["value"] == null).ToList())
            {
                o.Remove();
            }
        }
    }
}
