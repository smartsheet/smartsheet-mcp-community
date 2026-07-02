/// <summary>
/// MCP Schema Rewriting Proxy for Copilot Studio Custom Connector.
///
/// Splits the polymorphic Smartsheet cell "value" field into typed siblings so
/// Copilot's strict validation accepts it, then collapses it back on the way up.
///
///   tools/list  (response, server → Copilot):
///     For every cell schema (properties has both columnId and value), "value"
///     is replaced with stringValue / booleanValue / intValue / floatValue, and
///     dropped from "required".
///
///   tools/call  (request, Copilot → server):
///     Whichever typed field is set is collapsed back into a single "value", the
///     typed fields are stripped, and any cell left with a columnId but no value
///     is dropped (a valueless cell triggers Smartsheet error 1012).
/// </summary>
public class Script : ScriptBase
{
    private static readonly string[] SyntheticValueKeys =
        new[] { "stringValue", "booleanValue", "intValue", "floatValue" };

    public override async Task<HttpResponseMessage> ExecuteAsync()
    {
        var requestBody = string.Empty;
        if (this.Context.Request.Content != null)
        {
            requestBody = await this.Context.Request.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        JObject req = null;
        string method = null;
        if (!string.IsNullOrWhiteSpace(requestBody))
        {
            try
            {
                req = JObject.Parse(requestBody);
                method = req["method"]?.ToString();
            }
            catch { }
        }

        if (method == "tools/list")
        {
            return await HandleToolsList().ConfigureAwait(false);
        }

        if (method == "tools/call" && req != null)
        {
            return await HandleToolsCall(req, requestBody).ConfigureAwait(false);
        }

        return await this.Context.SendAsync(
            this.Context.Request,
            this.CancellationToken
        ).ConfigureAwait(false);
    }

    // ---- tools/list: rewrite the schema Copilot sees ----

    private async Task<HttpResponseMessage> HandleToolsList()
    {
        HttpResponseMessage upstream = await this.Context.SendAsync(
            this.Context.Request,
            this.CancellationToken
        ).ConfigureAwait(false);

        if (!upstream.IsSuccessStatusCode)
        {
            return upstream;
        }

        var body = await upstream.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
        {
            return upstream;
        }

        try
        {
            var json = JObject.Parse(body);
            if (json["result"] is JObject result && result["tools"] is JArray tools)
            {
                SanitizeSchemaRecursive(tools);
            }
            upstream.Content = CreateJsonContent(json.ToString(Newtonsoft.Json.Formatting.None));
        }
        catch
        {
            // Parse failed — return as-is.
        }

        return upstream;
    }

    private void SanitizeSchemaRecursive(JToken token)
    {
        if (token is JObject obj)
        {
            FixExclusiveMinMax(obj);
            SplitValueIntoTypedFields(obj);

            foreach (var key in obj.Properties().Select(p => p.Name).ToList())
            {
                SanitizeSchemaRecursive(obj[key]);
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                SanitizeSchemaRecursive(item);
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

        props["stringValue"] = new JObject
        {
            ["type"] = "string",
            ["description"] = "Cell value when it is text."
        };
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

    /// <summary>
    /// Normalizes exclusiveMinimum/Maximum into minimum/maximum, which Copilot's
    /// validator handles; applied wherever it appears in the schema.
    /// </summary>
    private void FixExclusiveMinMax(JObject obj)
    {
        var exMin = obj["exclusiveMinimum"];
        if (exMin != null && (exMin.Type == JTokenType.Integer || exMin.Type == JTokenType.Float))
        {
            if (exMin.Type == JTokenType.Integer)
            {
                long newMin = exMin.Value<long>() + 1;
                obj.Remove("exclusiveMinimum");
                if (obj["minimum"] == null || obj["minimum"].Value<long>() < newMin)
                    obj["minimum"] = newMin;
            }
            else
            {
                double v = exMin.Value<double>();
                obj.Remove("exclusiveMinimum");
                if (obj["minimum"] == null)
                    obj["minimum"] = v;
            }
        }

        var exMax = obj["exclusiveMaximum"];
        if (exMax != null && (exMax.Type == JTokenType.Integer || exMax.Type == JTokenType.Float))
        {
            if (exMax.Type == JTokenType.Integer)
            {
                long newMax = exMax.Value<long>() - 1;
                obj.Remove("exclusiveMaximum");
                if (obj["maximum"] == null || obj["maximum"].Value<long>() > newMax)
                    obj["maximum"] = newMax;
            }
            else
            {
                double v = exMax.Value<double>();
                obj.Remove("exclusiveMaximum");
                if (obj["maximum"] == null)
                    obj["maximum"] = v;
            }
        }
    }

    // ---- tools/call: collapse typed fields back into "value" ----

    private async Task<HttpResponseMessage> HandleToolsCall(JObject req, string originalBody)
    {
        string rewritten;
        try
        {
            CollapseSyntheticValuesRecursive(req);
            rewritten = req.ToString(Newtonsoft.Json.Formatting.None);
        }
        catch
        {
            rewritten = originalBody;
        }

        // Fresh outbound request so the modified body is unambiguously the one sent.
        var outbound = new HttpRequestMessage(
            this.Context.Request.Method,
            this.Context.Request.RequestUri);

        foreach (var header in this.Context.Request.Headers)
        {
            outbound.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        outbound.Content = CreateJsonContent(rewritten);

        return await this.Context.SendAsync(outbound, this.CancellationToken).ConfigureAwait(false);
    }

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
