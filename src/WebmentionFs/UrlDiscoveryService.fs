namespace WebmentionFs.Services

open System
open System.Net.Http
open System.Text
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open FSharp.Data
open WebmentionFs
open WebmentionFs.Constants
open Utils

type private DiscoveryAttempt =
    | Found of EndpointUrlData
    | Missing
    | Failed of string

/// <summary>Discovers Webmention endpoints from target URLs.</summary>
type UrlDiscoveryService internal
    (getHeaders: Uri -> Task<HttpResponseMessage>, getContent: Uri -> Task<HttpResponseMessage>) =

    let tryResolveEndpoint (target: Uri) (candidate: string) =
        if String.IsNullOrWhiteSpace candidate then None
        else
            match Uri.TryCreate(target, candidate.Trim()) with
            | true, endpoint when endpoint.IsAbsoluteUri &&
                                  (endpoint.Scheme = Uri.UriSchemeHttp || endpoint.Scheme = Uri.UriSchemeHttps) -> Some endpoint
            | _ -> None

    let splitLinkValues (value: string) =
        let values = ResizeArray<string>()
        let current = StringBuilder()
        let mutable inTarget = false
        let mutable inQuotedString = false
        let mutable escaped = false

        for character in value do
            if escaped then
                current.Append(character) |> ignore
                escaped <- false
            elif inQuotedString && character = '\\' then
                current.Append(character) |> ignore
                escaped <- true
            elif character = '"' then
                current.Append(character) |> ignore
                inQuotedString <- not inQuotedString
            elif not inQuotedString && character = '<' then
                current.Append(character) |> ignore
                inTarget <- true
            elif not inQuotedString && character = '>' then
                current.Append(character) |> ignore
                inTarget <- false
            elif character = ',' && not inTarget && not inQuotedString then
                values.Add(current.ToString())
                current.Clear() |> ignore
            else
                current.Append(character) |> ignore

        values.Add(current.ToString())
        values

    let tryFindHeaderEndpoint (response: HttpResponseMessage) (data: UrlData) =
        match response.Headers.TryGetValues("Link") with
        | false, _ -> None
        | true, values ->
            values
            |> Seq.collect splitLinkValues
            |> Seq.tryPick (fun value ->
                let openBracket = value.IndexOf('<')
                let closeBracket = value.IndexOf('>')
                if openBracket < 0 || closeBracket <= openBracket then None
                else
                    let relation = value.Substring(closeBracket + 1)
                    let hasWebmentionRel =
                        relation.Split(';', StringSplitOptions.RemoveEmptyEntries)
                        |> Array.exists (fun parameter ->
                            let parts = parameter.Split('=', 2)
                            parts.Length = 2 && parts.[0].Trim().Equals("rel", StringComparison.OrdinalIgnoreCase) &&
                            parts.[1].Trim().Trim('"', '\'').Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            |> Array.exists (fun rel -> rel.Equals("webmention", StringComparison.OrdinalIgnoreCase)))
                    if hasWebmentionRel then
                        tryResolveEndpoint data.Target (value.Substring(openBracket + 1, closeBracket - openBracket - 1))
                    else None)

    let discoverUrlInHeaderAsync (data: UrlData) = task {
        try
            use! response = getHeaders data.Target
            if not response.IsSuccessStatusCode && response.StatusCode <> Net.HttpStatusCode.MethodNotAllowed && response.StatusCode <> Net.HttpStatusCode.NotImplemented then
                return Failed "Webmention discovery failed: HTTP header request returned an unsuccessful status."
            else
                match tryFindHeaderEndpoint response data with
                | Some endpoint -> return Found { Endpoint = endpoint; RequestBody = data }
                | None -> return Missing
        with _ ->
            return Failed "Webmention discovery failed: HTTP header request failed."
    }

    let loadHtmlAsync (target: Uri) = task {
        try
            use! response = getContent target
            if not response.IsSuccessStatusCode then
                return Error "Webmention discovery failed: HTML request returned an unsuccessful status."
            else
                let! body = response.Content.ReadAsStringAsync()
                try return Ok (HtmlDocument.Parse body)
                with _ -> return Error "Webmention discovery failed: HTML parsing failed."
        with _ ->
            return Error "Webmention discovery failed: HTML request failed."
    }

    let discoverInDocument (data: UrlData) (document: HtmlDocument) selector =
        try
            getUrlFromSourceDocument document selector data.Target
            |> List.tryPick (tryResolveEndpoint data.Target)
            |> function
                | Some endpoint -> Found { Endpoint = endpoint; RequestBody = data }
                | None -> Missing
        with _ -> Failed "Webmention discovery failed: HTML endpoint inspection failed."

    let discoverUrlAsync (data: UrlData) = task {
        let! header = discoverUrlInHeaderAsync data
        match header with
        | Found endpoint -> return DiscoverySuccess endpoint
        | _ ->
            let headerError = match header with Failed error -> Some error | _ -> None
            let! html = loadHtmlAsync data.Target
            match html with
            | Ok document ->
                match discoverInDocument data document EndpointSelectors.linkElement with
                | Found endpoint -> return DiscoverySuccess endpoint
                | linkResult ->
                    match discoverInDocument data document EndpointSelectors.anchorElement with
                    | Found endpoint -> return DiscoverySuccess endpoint
                    | anchorResult ->
                        let failure =
                            [headerError; (match linkResult with Failed e -> Some e | _ -> None); (match anchorResult with Failed e -> Some e | _ -> None)]
                            |> List.tryPick id
                        return DiscoveryError (Option.defaultValue ErrorMessages.noEndpoint failure)
            | Error firstError ->
                // A fresh attempt preserves anchor fallback when the first HTML request or parse fails.
                let! retry = loadHtmlAsync data.Target
                match retry with
                | Ok document ->
                    match discoverInDocument data document EndpointSelectors.linkElement with
                    | Found endpoint -> return DiscoverySuccess endpoint
                    | _ ->
                        match discoverInDocument data document EndpointSelectors.anchorElement with
                        | Found endpoint -> return DiscoverySuccess endpoint
                        | _ -> return DiscoveryError (Option.defaultValue firstError headerError)
                | Error retryError -> return DiscoveryError retryError
    }

    let discoverUrlFromFormAsync (result: FormParseResult) =
        match result with
        | ParseSuccess data -> discoverUrlAsync data
        | ParseError error -> task { return DiscoveryError error }

    /// <summary>Creates a service that uses the supplied HTTP client for discovery requests.</summary>
    /// <param name="httpClient">The HTTP client. Its lifetime remains owned by the caller.</param>
    new (httpClient: HttpClient) =
        UrlDiscoveryService(
            (fun uri -> getDocumentHeadersWithClientAsync httpClient uri),
            (fun uri -> getDocumentContentWithClientAsync httpClient uri))

    /// Creates a service that uses the default HTTP transport.
    new () = UrlDiscoveryService(getDocumentHeadersAsync, getDocumentContentAsync)

    /// <summary>Discovers an endpoint from an incoming HTTP request.</summary>
    member _.DiscoverEndpointAsync (req: HttpRequest) = task {
        return! discoverUrlFromFormAsync (getSourceAndTargetUrlsFromFormBody req)
    }

    /// <summary>Discovers an endpoint from source and target URLs.</summary>
    member _.DiscoverEndpointAsync (data: UrlData) = discoverUrlAsync data
