// Net.cs - the net ability: a request to anything this computer can reach, which is more than Onsay can reach itself.
// Onsay's own side will not touch a private address, on purpose, so this is the only way to something running on this
// computer or on the network it is on: a program's own port, a browser being driven, a printer, a box on the desk.
//
// Send to net either a URL on its own, or {"url":"...","method":"POST","headers":{...},"body":"..."}. It answers with
// the status, the content type and the body, in the step the request started. Nothing is recorded on its own: it goes
// where it is sent and nowhere else.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;

namespace Onsay.Abilities;

static class NetAbility
{
    const string Place = "net";
    const int BatchSize = 1;
    const int MaxBodyChars = 20_000;
    const int TimeoutMs = 30_000;

    [STAThread]
    static void Main()
    {
        // .NET 4.8 still asks for the older ways first, which most of the web has stopped answering.
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
        ServicePointManager.Expect100Continue = false;
        Ability.OnEvent(Act);
        Introduce();
        Ability.RunUntilOnsayCloses();
    }

    static void Introduce()
    {
        var about = new Dictionary<string, object?>
        {
            ["send one of"] = new Dictionary<string, object?>
            {
                ["a URL"] = "The URL on its own as the data, for a plain GET.",
                ["a request"] = "{\"url\":\"http://127.0.0.1:9222/json\",\"method\":\"POST\",\"headers\":{\"Content-Type\":\"application/json\"},\"body\":\"...\"}",
            },
            ["reaches"] = "Anything this computer can reach, including 127.0.0.1 and the network it is on, which nothing on Onsay's own side can reach.",
            ["answers"] = "The status, the content type and the body, cut if it is very long.",
        };
        Ability.Introduce(Place, "A web request made from this computer. Send it a URL, or a URL with a method, headers and a body.", about);
    }

    static void Act(ReceivedEvent received)
    {
        if (received.Seen) return;   // an answer that came back is not a request to make again
        if (!string.Equals(received.To, Place, StringComparison.OrdinalIgnoreCase)) return;
        string answer;
        try
        {
            answer = Fetch(received.Text.Trim());
        }
        catch (WebException failed)
        {
            answer = FromResponse(failed.Response as HttpWebResponse) ?? $"It couldn't be reached: {failed.Message}";
        }
        catch (Exception error)
        {
            answer = $"It couldn't be reached: {error.Message}";
        }
        Ability.Record(Place, received.From, answer, BatchSize, new Dictionary<string, object?> { ["done"] = true });
    }

    static string Fetch(string asked)
    {
        var url = asked;
        var method = "GET";
        var body = "";
        var headers = new Dictionary<string, object>();
        if (asked.StartsWith("{"))
        {
            var fields = new JavaScriptSerializer().DeserializeObject(asked) as Dictionary<string, object> ?? new Dictionary<string, object>();
            url = fields.TryGetValue("url", out var given) ? $"{given}" : "";
            if (fields.TryGetValue("method", out var verb)) method = $"{verb}".ToUpperInvariant();
            if (fields.TryGetValue("body", out var sending)) body = sending is string text ? text : new JavaScriptSerializer().Serialize(sending);
            if (fields.TryGetValue("headers", out var given2) && given2 is Dictionary<string, object> named) headers = named;
            if (body.Length > 0 && method == "GET") method = "POST";
        }
        if (url.Length == 0) return "That needs a url. Send the URL on its own, or {\"url\":\"...\"}.";
        if (!url.StartsWith("http://") && !url.StartsWith("https://")) url = "http://" + url;

        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Method = method;
        request.Timeout = TimeoutMs;
        request.ReadWriteTimeout = TimeoutMs;
        request.AllowAutoRedirect = true;
        request.UserAgent = "Onsay";
        foreach (var header in headers) SetHeader(request, header.Key, $"{header.Value}");
        if (body.Length > 0)
        {
            if (request.ContentType is null) request.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(body);
            request.ContentLength = bytes.Length;
            using var sending = request.GetRequestStream();
            sending.Write(bytes, 0, bytes.Length);
        }
        using var response = (HttpWebResponse)request.GetResponse();
        return FromResponse(response)!;
    }

    // The ones Windows keeps for itself have to be set on the request rather than added to its headers.
    static void SetHeader(HttpWebRequest request, string name, string value)
    {
        switch (name.ToLowerInvariant())
        {
            case "content-type": request.ContentType = value; break;
            case "accept": request.Accept = value; break;
            case "user-agent": request.UserAgent = value; break;
            case "referer": request.Referer = value; break;
            case "host": request.Host = value; break;
            default: request.Headers[name] = value; break;
        }
    }

    static string? FromResponse(HttpWebResponse? response)
    {
        if (response is null) return null;
        using var reading = response.GetResponseStream();
        var body = reading is null ? "" : new StreamReader(reading, Encoding.UTF8).ReadToEnd();
        var cut = body.Length > MaxBodyChars ? body.Substring(0, MaxBodyChars) + "\n(cut here: the answer is longer)" : body;
        return $"{(int)response.StatusCode} {response.StatusDescription}\n{response.ContentType}\n\n{cut}";
    }
}
