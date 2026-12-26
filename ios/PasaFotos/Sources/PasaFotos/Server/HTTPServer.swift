import Foundation
import Network

/// Servidor HTTP/1.1 mínimo sobre Network.framework.
/// Sin dependencias externas: parser de peticiones con `Connection: close`
/// y envío de archivos por trozos con control de flujo.
final class HTTPServer: @unchecked Sendable {
    typealias Handler = @Sendable (HTTPRequest) async -> HTTPResponse

    enum ServerError: LocalizedError {
        case invalidPort
        case invalidServiceName

        var errorDescription: String? {
            switch self {
            case .invalidPort: return "Puerto inválido."
            case .invalidServiceName: return "Nombre de servicio Bonjour inválido."
            }
        }
    }

    private let port: UInt16
    private let queue = DispatchQueue(label: "com.pasafotos.httpserver")
    private let handler: Handler
    private var listener: NWListener?
    private let maxHeadBytes = 64 * 1024
    private let maxBodyBytes = 1 << 20
    private let chunkSize = 256 * 1024

    /// Se invoca desde la cola interna del servidor.
    var onStateChange: (@Sendable (NWListener.State) -> Void)?

    init(port: UInt16, handler: @escaping Handler) {
        self.port = port
        self.handler = handler
    }

    func start(serviceName: String) throws {
        guard !serviceName.isEmpty else { throw ServerError.invalidServiceName }
        stop()
        let parameters = NWParameters.tcp
        parameters.allowLocalEndpointReuse = true
        guard let nwPort = NWEndpoint.Port(rawValue: port) else { throw ServerError.invalidPort }

        let listener = try NWListener(using: parameters, on: nwPort)
        listener.service = NWListener.Service(name: serviceName, type: "_pasafotos._tcp")
        listener.newConnectionHandler = { [weak self] connection in
            guard let self else {
                connection.cancel()
                return
            }
            connection.start(queue: self.queue)
            self.receiveHead(on: connection, buffer: Data())
        }
        listener.stateUpdateHandler = { [weak self] state in
            self?.onStateChange?(state)
        }
        listener.start(queue: queue)
        self.listener = listener
    }

    func stop() {
        listener?.cancel()
        listener = nil
    }

    // MARK: - Recepción

    private func receiveHead(on connection: NWConnection, buffer: Data) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 64 * 1024) { [weak self] data, _, isComplete, error in
            guard let self else {
                connection.cancel()
                return
            }
            var accumulated = buffer
            if let data, !data.isEmpty {
                accumulated.append(data)
            }

            if let range = accumulated.range(of: Data("\r\n\r\n".utf8)) {
                let headData = accumulated.subdata(in: 0..<range.lowerBound)
                let rest = accumulated.subdata(in: (range.lowerBound + 4)..<accumulated.count)
                guard let headText = String(data: headData, encoding: .utf8),
                      let head = ParsedRequestHead(text: headText) else {
                    self.send(HTTPResponse.error(400, "Petición HTTP inválida."), on: connection)
                    return
                }
                if let length = head.contentLength {
                    if length < 0 || length > self.maxBodyBytes {
                        self.send(HTTPResponse.error(413, "Cuerpo de la petición demasiado grande."), on: connection)
                        return
                    }
                    if rest.count >= length {
                        self.dispatch(head: head, body: Data(rest.prefix(length)), on: connection)
                    } else {
                        self.receiveBody(on: connection, head: head, buffer: rest, expected: length)
                    }
                } else {
                    self.dispatch(head: head, body: Data(), on: connection)
                }
            } else if error != nil || isComplete {
                connection.cancel()
            } else if accumulated.count > self.maxHeadBytes {
                self.send(HTTPResponse.error(431, "Cabeceras demasiado grandes."), on: connection)
            } else {
                self.receiveHead(on: connection, buffer: accumulated)
            }
        }
    }

    private func receiveBody(on connection: NWConnection, head: ParsedRequestHead, buffer: Data, expected: Int) {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 64 * 1024) { [weak self] data, _, isComplete, error in
            guard let self else {
                connection.cancel()
                return
            }
            var accumulated = buffer
            if let data, !data.isEmpty {
                accumulated.append(data)
            }
            if accumulated.count >= expected {
                self.dispatch(head: head, body: Data(accumulated.prefix(expected)), on: connection)
            } else if error != nil || isComplete {
                connection.cancel()
            } else {
                self.receiveBody(on: connection, head: head, buffer: accumulated, expected: expected)
            }
        }
    }

    private func dispatch(head: ParsedRequestHead, body: Data, on connection: NWConnection) {
        let request = HTTPRequest.make(method: head.method, target: head.target, headers: head.headers, body: body)
        let handler = self.handler
        Task {
            let response = await handler(request)
            self.send(response, on: connection)
        }
    }

    // MARK: - Envío

    private func send(_ response: HTTPResponse, on connection: NWConnection) {
        var headers = response.headers
        headers["Connection"] = "close"
        headers["Server"] = "PasaFotos"

        switch response.body {
        case .data(let body):
            headers["Content-Length"] = String(body.count)
            var payload = Data((self.head(for: response.status, headers: headers) + "\r\n\r\n").utf8)
            payload.append(body)
            connection.send(content: payload, contentContext: .finalMessage, isComplete: true, completion: .contentProcessed { _ in
                connection.cancel()
            })
        case .file(let url, let offset, let length):
            headers["Content-Length"] = String(length)
            let headData = Data((self.head(for: response.status, headers: headers) + "\r\n\r\n").utf8)
            connection.send(content: headData, completion: .contentProcessed { [weak self] error in
                guard error == nil, let self else {
                    connection.cancel()
                    return
                }
                self.sendFile(url: url, offset: offset, remaining: length, on: connection)
            })
        }
    }

    private func head(for status: Int, headers: [String: String]) -> String {
        var lines = ["HTTP/1.1 \(status) \(HTTPStatus.reason(status))"]
        for (key, value) in headers {
            lines.append("\(key): \(value)")
        }
        return lines.joined(separator: "\r\n")
    }

    private func sendFile(url: URL, offset: Int64, remaining: Int64, on connection: NWConnection) {
        guard remaining > 0 else {
            connection.send(content: nil, contentContext: .finalMessage, isComplete: true, completion: .contentProcessed { _ in
                connection.cancel()
            })
            return
        }
        guard let handle = try? FileHandle(forReadingFrom: url) else {
            connection.cancel()
            return
        }
        do {
            try handle.seek(toOffset: UInt64(offset))
        } catch {
            try? handle.close()
            connection.cancel()
            return
        }
        pumpFile(handle: handle, remaining: remaining, on: connection)
    }

    private func pumpFile(handle: FileHandle, remaining: Int64, on connection: NWConnection) {
        if remaining <= 0 {
            try? handle.close()
            connection.send(content: nil, contentContext: .finalMessage, isComplete: true, completion: .contentProcessed { _ in
                connection.cancel()
            })
            return
        }
        let toRead = Int(min(Int64(chunkSize), remaining))
        do {
            guard let chunk = try handle.read(upToCount: toRead), !chunk.isEmpty else {
                // El archivo se acortó o desapareció: mejor cortar que enviar datos incompletos.
                try? handle.close()
                connection.cancel()
                return
            }
            connection.send(content: chunk, completion: .contentProcessed { [weak self] error in
                if error != nil {
                    try? handle.close()
                    connection.cancel()
                    return
                }
                self?.pumpFile(handle: handle, remaining: remaining - Int64(chunk.count), on: connection)
            })
        } catch {
            try? handle.close()
            connection.cancel()
        }
    }
}
