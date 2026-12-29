module WebmentionFs.Tests

open System
open System.Net
open System.Net.Http
open System.Text
open System.Threading.Tasks
open Xunit
open WebmentionFs
open WebmentionFs.Services

type private DiscoveryHandler() =
    inherit HttpMessageHandler()

    let requests = ResizeArray<HttpMethod * string>()

    override _.SendAsync(request, _) =
        let userAgent = request.Headers.UserAgent |> Seq.map string |> String.concat " "
        requests.Add(request.Method, userAgent)
        let result = new HttpResponseMessage(HttpStatusCode.OK)
        if request.Method = HttpMethod.Get then
            result.Content <- new StringContent("<link rel='webmention' href='/wm'>", Encoding.UTF8, "text/html")
        Task.FromResult(result)

    member _.Requests = requests |> Seq.toList

let private discoveryData =
    { Source = Uri("https://source.example/note"); Target = Uri("https://target.example/posts/article") }

let private response (status: HttpStatusCode) (body: string option) (link: string option) =
    let result = new HttpResponseMessage(status)
    match body with
    | Some html -> result.Content <- new StringContent(html, Encoding.UTF8, "text/html")
    | None -> ()
    match link with
    | Some value -> result.Headers.TryAddWithoutValidation("Link", value) |> ignore
    | None -> ()
    result

let private fixture (headerLink: string option) (htmlResponses: string list) =
    let calls = ResizeArray<string>()
    let remaining = System.Collections.Generic.Queue<string>(htmlResponses)
    let getHeaders _ =
        calls.Add("HEAD")
        Task.FromResult(response HttpStatusCode.OK None headerLink)
    let getContent _ =
        calls.Add("GET")
        if remaining.Count = 0 then failwith "Unexpected HTML request"
        Task.FromResult(response HttpStatusCode.OK (Some (remaining.Dequeue())) None)
    UrlDiscoveryService(getHeaders, getContent), calls

let private endpoint = function
    | DiscoverySuccess data -> data.Endpoint.OriginalString
    | DiscoveryError error -> failwithf "Expected discovery success, got %s" error

[<Fact>]
let ``A valid header returns before malformed HTML is requested`` () = task {
    let service, calls = fixture (Some "<https://target.example/wm>; rel=\"webmention\"") []
    let! result = service.DiscoverEndpointAsync(discoveryData)
    Assert.Equal("https://target.example/wm", endpoint result)
    Assert.Equal<string list>(["HEAD"], List.ofSeq calls)
}

[<Fact>]
let ``A comma inside a Link endpoint URI is preserved`` () = task {
    let service, calls = fixture (Some "<https://target.example/wm?tags=a,b>; title=\"some, label\"; rel=\"webmention\"") []
    let! result = service.DiscoverEndpointAsync(discoveryData)
    Assert.Equal("https://target.example/wm?tags=a,b", endpoint result)
    Assert.Equal<string list>(["HEAD"], List.ofSeq calls)
}

[<Fact>]
let ``HTML link discovery returns its endpoint using one document request`` () = task {
    let html = "<html><head><link rel='webmention' href='/wm'></head><body></body></html>"
    let service, calls = fixture None [html]
    let! result = service.DiscoverEndpointAsync(discoveryData)
    Assert.Equal("https://target.example/wm", endpoint result)
    Assert.Equal<string list>(["HEAD"; "GET"], List.ofSeq calls)
}

[<Fact>]
let ``HTML anchor fallback works when no link endpoint exists`` () = task {
    let html = "<html><body><a rel='webmention' href='../wm?site=1'>Send</a></body></html>"
    let service, _ = fixture None [html]
    let! result = service.DiscoverEndpointAsync(discoveryData)
    Assert.Equal("https://target.example/wm?site=1", endpoint result)
}

[<Fact>]
let ``Malformed HTML returns a discovery error without faulting the task`` () = task {
    let service, calls = fixture None ["<"; "<"]
    let! result = service.DiscoverEndpointAsync(discoveryData)
    match result with
    | DiscoveryError error -> Assert.Contains("HTML parsing failed", error)
    | DiscoverySuccess _ -> Assert.Fail("Malformed HTML must not produce an endpoint")
    Assert.Equal<string list>(["HEAD"; "GET"; "GET"], List.ofSeq calls)
}

[<Fact>]
let ``A failed header request still permits HTML fallback`` () = task {
    let calls = ResizeArray<string>()
    let getHeaders _ = task {
        calls.Add("HEAD")
        do! Task.Yield()
        return raise (HttpRequestException())
    }
    let getContent _ =
        calls.Add("GET")
        Task.FromResult(response HttpStatusCode.OK (Some "<link rel='webmention' href='/wm'>") None)
    let service = UrlDiscoveryService(getHeaders, getContent)
    let! result = service.DiscoverEndpointAsync(discoveryData)
    Assert.Equal("https://target.example/wm", endpoint result)
    Assert.Equal<string list>(["HEAD"; "GET"], List.ofSeq calls)
}

[<Fact>]
let ``An HTML parse failure does not prevent anchor fallback on the next response`` () = task {
    let service, calls = fixture None ["<"; "<a rel='webmention' href='/anchor'>Send</a>"]
    let! result = service.DiscoverEndpointAsync(discoveryData)
    Assert.Equal("https://target.example/anchor", endpoint result)
    Assert.Equal<string list>(["HEAD"; "GET"; "GET"], List.ofSeq calls)
}

[<Fact>]
let ``An HTML retry searches link elements before anchor fallback`` () = task {
    let service, calls = fixture None ["<"; "<link rel='webmention' href='/link'>"]
    let! result = service.DiscoverEndpointAsync(discoveryData)
    Assert.Equal("https://target.example/link", endpoint result)
    Assert.Equal<string list>(["HEAD"; "GET"; "GET"], List.ofSeq calls)
}

[<Fact>]
let ``Link endpoint takes precedence over anchor in the same document`` () = task {
    let html = "<link rel='webmention' href='/link'><a rel='webmention' href='/anchor'>Send</a>"
    let service, calls = fixture None [html]
    let! result = service.DiscoverEndpointAsync(discoveryData)
    Assert.Equal("https://target.example/link", endpoint result)
    Assert.Equal<string list>(["HEAD"; "GET"], List.ofSeq calls)
}

[<Fact>]
let ``No advertised endpoint preserves the existing consumer error`` () = task {
    let service, _ = fixture None ["<html><body>Nothing here</body></html>"]
    let! result = service.DiscoverEndpointAsync(discoveryData)
    match result with
    | DiscoveryError error -> Assert.Equal("No webmention endpoint available", error)
    | DiscoverySuccess _ -> Assert.Fail("Expected no endpoint")
}

[<Fact>]
let ``Injected HttpClient sends the configured User-Agent for discovery`` () = task {
    use handler = new DiscoveryHandler()
    use client = new HttpClient(handler)
    client.DefaultRequestHeaders.UserAgent.ParseAdd("ExampleWebmentions/1.0")

    let service = new UrlDiscoveryService(client)
    let! result = service.DiscoverEndpointAsync(discoveryData)

    Assert.Equal("https://target.example/wm", endpoint result)
    Assert.Equal<HttpMethod list>([HttpMethod.Head; HttpMethod.Get], handler.Requests |> List.map fst)
    Assert.All(handler.Requests, fun (_, userAgent) -> Assert.Contains("ExampleWebmentions/1.0", userAgent))
}

/// <summary>
/// Tests for Domain types and basic functionality
/// </summary>
[<Fact>]
let ``UrlData can be created with valid URIs`` () =
    let source = new Uri("https://example.com/source")
    let target = new Uri("https://example.com/target")
    let urlData = { Source = source; Target = target }
    
    Assert.Equal(source, urlData.Source)
    Assert.Equal(target, urlData.Target)

[<Fact>]
let ``EndpointUrlData can be created with endpoint and request body`` () =
    let endpoint = new Uri("https://example.com/webmention")
    let source = new Uri("https://example.com/source")
    let target = new Uri("https://example.com/target")
    let requestBody = { Source = source; Target = target }
    let endpointData = { Endpoint = endpoint; RequestBody = requestBody }
    
    Assert.Equal(endpoint, endpointData.Endpoint)
    Assert.Equal(requestBody, endpointData.RequestBody)

[<Fact>]
let ``MentionTypes can represent different mention types`` () =
    let mentionTypes = { 
        IsBookmark = true
        IsLike = false
        IsReply = false
        IsRepost = false
    }
    
    Assert.True(mentionTypes.IsBookmark)
    Assert.False(mentionTypes.IsLike)
    Assert.False(mentionTypes.IsReply)
    Assert.False(mentionTypes.IsRepost)

[<Fact>]
let ``Webmention can be created with request body and mentions`` () =
    let source = new Uri("https://example.com/source")
    let target = new Uri("https://example.com/target")
    let requestBody = { Source = source; Target = target }
    let mentions = { 
        IsBookmark = false
        IsLike = true
        IsReply = false
        IsRepost = false
    }
    let webmention = { RequestBody = requestBody; Mentions = mentions }
    
    Assert.Equal(requestBody, webmention.RequestBody)
    Assert.True(webmention.Mentions.IsLike)
