/// <summary>
/// MCP Schema Rewriting Proxy for Copilot Studio Custom Connector.
///
/// Only fix applied:
///   - exclusiveMinimum (number) → minimum (number + 1 for integers)
///   - exclusiveMaximum (number) → maximum (number - 1 for integers)
///
/// This fix is applied recursively throughout the entire tools/list response,
/// including inside anyOf branches, $defs blocks, nested properties, etc.
/// </summary>
public class Script : ScriptBase
{
    public override async Task<HttpResponseMessage> ExecuteAsync()
    {
        var requestBody = string.Empty;
        if (this.Context.Request.Content != null)
        {
            requestBody = await this.Context.Request.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        string method = null;
        if (!string.IsNullOrWhiteSpace(requestBody))
        {
            try
            {
                var req = JObject.Parse(requestBody);
                method = req["method"]?.ToString();
            }
            catch { }
        }

        // Only intercept tools/list
        if (method == "tools/list")
        {
            return await HandleToolsList().ConfigureAwait(false);
        }

        // Everything else: forward unchanged
        return await this.Context.SendAsync(
            this.Context.Request,
            this.CancellationToken
        ).ConfigureAwait(false);
    }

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
                // Walk the entire tools array and fix exclusiveMinimum/Maximum everywhere
                FixExclusiveMinMaxRecursive(tools);
            }

            upstream.Content = CreateJsonContent(json.ToString(Newtonsoft.Json.Formatting.None));
        }
        catch
        {
            // Parse failed — return as-is
        }

        return upstream;
    }

    /// <summary>
    /// Recursively walks any JToken tree and fixes exclusiveMinimum/Maximum
    /// on every JObject it encounters, no matter how deeply nested.
    /// </summary>
    private void FixExclusiveMinMaxRecursive(JToken token)
    {
        if (token is JObject obj)
        {
            FixExclusiveMinMax(obj);

            foreach (var key in obj.Properties().Select(p => p.Name).ToList())
            {
                FixExclusiveMinMaxRecursive(obj[key]);
            }
        }
        else if (token is JArray arr)
        {
            foreach (var item in arr)
            {
                FixExclusiveMinMaxRecursive(item);
            }
        }
    }

    private void FixExclusiveMinMax(JObject obj)
    {
        // --- exclusiveMinimum ---
        var exMin = obj["exclusiveMinimum"];
        if (exMin != null && (exMin.Type == JTokenType.Integer || exMin.Type == JTokenType.Float))
        {
            if (exMin.Type == JTokenType.Integer)
            {
                long v = exMin.Value<long>();
                obj.Remove("exclusiveMinimum");
                long newMin = v + 1;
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

        // --- exclusiveMaximum ---
        var exMax = obj["exclusiveMaximum"];
        if (exMax != null && (exMax.Type == JTokenType.Integer || exMax.Type == JTokenType.Float))
        {
            if (exMax.Type == JTokenType.Integer)
            {
                long v = exMax.Value<long>();
                obj.Remove("exclusiveMaximum");
                long newMax = v - 1;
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
}