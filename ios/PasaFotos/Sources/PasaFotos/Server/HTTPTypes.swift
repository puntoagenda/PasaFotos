import Foundation

struct HTTPRequest: Sendable {
    var method: String
    var path: String
    var query: [String: String]
    /// Cabeceras con los nombres en minúsculas.
    var headers: [String: String]
    var body: Data

    func header(_ name: String) -> String? {
        headers[name.lowercased()]
    }

    static func make(method: String, target: String, headers: [String: String], body: Data) -> HTTPRequest {
        var path = target
        var query: [String: String] = [:]
        if let qIndex = target.firstIndex(of: "?") {
            path = String(target[..<qIndex])
            let queryString = String(target[target.index(after: qIndex)...])
            for pair in queryString.split(separator: "&", omittingEmptySubsequences: true) {
                let kv = pair.split(separator: "=", maxSplits: 1, omittingEmptySubsequences: false)
                let rawKey = kv.first.map(String.init) ?? ""
                let rawValue = kv.count > 1 ? String(kv[1]) : ""
                let key = rawKey.removingPercentEncoding ?? rawKey
                let value = (rawValue.replacingOccurrences(of: "+", with: " ")).removingPercentEncoding ?? rawValue
                if !key.isEmpty {
                    query[key] = value
                }
            }
        }
        return HTTPRequest(method: method.uppercased(), path: path, query: query, headers: headers, body: body)
    }
}

enum HTTPBody: Sendable {
    case data(Data)
    case file(url: URL, offset: Int64, length: Int64)
}

struct HTTPResponse: Sendable {
    var status: Int
    var headers: [String: String]
    var body: HTTPBody

    static func json<T: Encodable>(_ value: T, status: Int = 200, extraHeaders: [String: String] = [:]) -> HTTPResponse {
        var data = Data()
        do {
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.withoutEscapingSlashes]
            data = try encoder.encode(value)
        } catch {
            data = Data("{\"error\":\"No se pudo serializar la respuesta\"}".utf8)
        }
        var headers = extraHeaders
        headers["Content-Type"] = "application/json; charset=utf-8"
        return HTTPResponse(status: status, headers: headers, body: .data(data))
    }

    static func error(_ status: Int, _ message: String) -> HTTPResponse {
        json(ErrorResponse(error: message), status: status)
    }
}

enum HTTPStatus {
    static func reason(_ code: Int) -> String {
        switch code {
        case 200: return "OK"
        case 204: return "No Content"
        case 206: return "Partial Content"
        case 400: return "Bad Request"
        case 403: return "Forbidden"
        case 404: return "Not Found"
        case 405: return "Method Not Allowed"
        case 409: return "Conflict"
        case 413: return "Payload Too Large"
        case 416: return "Range Not Satisfiable"
        case 431: return "Request Header Fields Too Large"
        case 500: return "Internal Server Error"
        case 503: return "Service Unavailable"
        default: return "OK"
        }
    }
}

/// Cabeceras de la petición ya parseadas.
struct ParsedRequestHead {
    let method: String
    let target: String
    let headers: [String: String]
    let contentLength: Int?

    init?(text: String) {
        let lines = text.components(separatedBy: "\r\n")
        guard let requestLine = lines.first else { return nil }
        let parts = requestLine.split(separator: " ", maxSplits: 2, omittingEmptySubsequences: true)
        guard parts.count >= 2 else { return nil }
        method = String(parts[0]).uppercased()
        target = String(parts[1])

        var parsed: [String: String] = [:]
        for line in lines.dropFirst() {
            guard let colon = line.firstIndex(of: ":") else { continue }
            let key = String(line[..<colon]).trimmingCharacters(in: .whitespaces).lowercased()
            let value = String(line[line.index(after: colon)...]).trimmingCharacters(in: .whitespaces)
            if !key.isEmpty {
                parsed[key] = value
            }
        }
        headers = parsed
        if let raw = parsed["content-length"], let value = Int(raw) {
            contentLength = value
        } else {
            contentLength = nil
        }
    }
}
