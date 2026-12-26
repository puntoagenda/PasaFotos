import SwiftUI
import Photos
import UIKit

struct ContentView: View {
    @EnvironmentObject private var model: AppModel

    var body: some View {
        ZStack {
            Color(.systemGroupedBackground).ignoresSafeArea()
            ScrollView {
                VStack(spacing: 16) {
                    header
                    statusCard
                    serverButton
                    if !model.backgroundNote.isEmpty {
                        noteBanner
                    }
                    permissionsCard
                    stepsCard
                    if !model.logs.isEmpty {
                        logCard
                    }
                    footer
                }
                .padding(.horizontal, 20)
                .padding(.top, 12)
                .padding(.bottom, 28)
            }
        }
        .tint(.accentColor)
    }

    // MARK: - Cabecera

    private var header: some View {
        VStack(spacing: 10) {
            ZStack {
                RoundedRectangle(cornerRadius: 24, style: .continuous)
                    .fill(
                        LinearGradient(
                            colors: [Color.accentColor, Color.accentColor.opacity(0.62)],
                            startPoint: .topLeading,
                            endPoint: .bottomTrailing
                        )
                    )
                    .frame(width: 84, height: 84)
                    .shadow(color: Color.accentColor.opacity(0.32), radius: 14, y: 8)
                Image(systemName: "photo.on.rectangle.angled")
                    .font(.system(size: 36, weight: .semibold))
                    .foregroundStyle(.white)
            }
            Text("PasaFotos")
                .font(.largeTitle.bold())
            Text("Tus fotos y videos, directo a tu PC por Wi-Fi o cable USB.")
                .font(.subheadline)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
        }
        .padding(.top, 6)
        .padding(.bottom, 2)
    }

    // MARK: - Estado del servidor

    private var statusColor: Color {
        switch model.state {
        case .running: return .green
        case .starting: return .orange
        case .failed: return .red
        case .stopped: return .gray
        }
    }

    private var statusTitle: String {
        switch model.state {
        case .running: return "Servidor activo"
        case .starting: return "Iniciando…"
        case .failed: return "Error al iniciar"
        case .stopped: return "Servidor detenido"
        }
    }

    private var statusCard: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(spacing: 10) {
                Circle()
                    .fill(statusColor)
                    .frame(width: 11, height: 11)
                Text(statusTitle)
                    .font(.headline)
                Spacer()
                if case .running(let port) = model.state {
                    Text("puerto \(port)")
                        .font(.footnote.monospaced())
                        .foregroundStyle(.secondary)
                }
            }

            switch model.state {
            case .running:
                if model.wifiURLs.isEmpty {
                    Label(
                        "Sin conexión Wi-Fi. Únete a la misma red que el PC o usa el cable USB.",
                        systemImage: "wifi.exclamationmark"
                    )
                    .font(.footnote)
                    .foregroundStyle(.secondary)
                } else {
                    VStack(alignment: .leading, spacing: 8) {
                        Text("En PasaFotos para Windows pulsa «Buscar» o escribe esta dirección:")
                            .font(.footnote)
                            .foregroundStyle(.secondary)
                        ForEach(model.wifiURLs, id: \.self) { url in
                            addressRow(url)
                        }
                    }
                }
            case .failed(let message):
                Text(message)
                    .font(.footnote)
                    .foregroundStyle(.red)
            case .stopped:
                Text("El servidor está detenido. Inícialo para que tu PC pueda conectarse.")
                    .font(.footnote)
                    .foregroundStyle(.secondary)
            case .starting:
                Text("Abriendo el servidor y anunciándolo en la red local…")
                    .font(.footnote)
                    .foregroundStyle(.secondary)
            }
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            Color(.secondarySystemGroupedBackground),
            in: RoundedRectangle(cornerRadius: 20, style: .continuous)
        )
    }

    private func addressRow(_ url: String) -> some View {
        HStack(spacing: 10) {
            Image(systemName: "wifi")
                .font(.subheadline)
                .foregroundStyle(Color.accentColor)
            Text(url)
                .font(.system(.subheadline, design: .monospaced))
                .textSelection(.enabled)
                .lineLimit(1)
                .minimumScaleFactor(0.65)
            Spacer(minLength: 4)
            Button {
                UIPasteboard.general.string = url
            } label: {
                Image(systemName: "doc.on.doc")
                    .font(.footnote)
            }
            .buttonStyle(.bordered)
            .accessibilityLabel("Copiar dirección")
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 10)
        .background(
            Color(.tertiarySystemGroupedBackground),
            in: RoundedRectangle(cornerRadius: 12, style: .continuous)
        )
    }

    private var isServerActive: Bool {
        switch model.state {
        case .running, .starting: return true
        case .stopped, .failed: return false
        }
    }

    private var serverButton: some View {
        Button {
            withAnimation(.snappy) {
                model.toggleServer()
            }
        } label: {
            Label(
                isServerActive ? "Detener servidor" : (model.state == .stopped ? "Iniciar servidor" : "Reintentar"),
                systemImage: isServerActive ? "stop.circle.fill" : "play.circle.fill"
            )
            .font(.headline)
            .frame(maxWidth: .infinity)
            .padding(.vertical, 6)
        }
        .buttonStyle(.borderedProminent)
        .controlSize(.large)
        .tint(isServerActive ? .red : .accentColor)
    }

    private var noteBanner: some View {
        HStack(alignment: .top, spacing: 10) {
            Image(systemName: "exclamationmark.triangle.fill")
                .foregroundStyle(.orange)
            Text(model.backgroundNote)
                .font(.footnote)
                .foregroundStyle(.primary)
            Spacer(minLength: 0)
        }
        .padding(14)
        .background(
            Color.orange.opacity(0.14),
            in: RoundedRectangle(cornerRadius: 16, style: .continuous)
        )
    }

    // MARK: - Permisos

    private var photoIcon: String {
        switch model.photoStatus {
        case .authorized, .limited: return "checkmark.circle.fill"
        case .notDetermined: return "questionmark.circle.fill"
        default: return "xmark.circle.fill"
        }
    }

    private var photoColor: Color {
        switch model.photoStatus {
        case .authorized, .limited: return .green
        case .notDetermined: return .orange
        default: return .red
        }
    }

    private var photoText: String {
        switch model.photoStatus {
        case .authorized:
            return "Permiso concedido: la app puede leer tus fotos y videos."
        case .limited:
            return "Acceso limitado: solo se verán los elementos que autorices en Ajustes."
        case .denied, .restricted:
            return "Sin permiso. Actívalo en Ajustes › PasaFotos › Fotos para poder transferir."
        case .notDetermined:
            return "Todavía no se ha pedido permiso para acceder a la fototeca."
        @unknown default:
            return "Estado de permiso desconocido."
        }
    }

    private var permissionsCard: some View {
        HStack(alignment: .top, spacing: 12) {
            Image(systemName: photoIcon)
                .font(.title3)
                .foregroundStyle(photoColor)
                .frame(width: 28)
            VStack(alignment: .leading, spacing: 8) {
                Text("Acceso a Fotos")
                    .font(.subheadline.weight(.semibold))
                Text(photoText)
                    .font(.footnote)
                    .foregroundStyle(.secondary)
                switch model.photoStatus {
                case .notDetermined:
                    Button("Permitir acceso") {
                        Task { await model.requestPhotoAccess() }
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                case .denied, .restricted, .limited:
                    Button("Abrir Ajustes") {
                        model.openSettings()
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.small)
                default:
                    EmptyView()
                }
            }
            Spacer(minLength: 0)
        }
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            Color(.secondarySystemGroupedBackground),
            in: RoundedRectangle(cornerRadius: 20, style: .continuous)
        )
    }

    // MARK: - Pasos

    private var stepsCard: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Cómo se usa")
                .font(.subheadline.weight(.semibold))
            stepRow(1, "wifi", "Conecta el iPhone y el PC a la misma red Wi-Fi, o enchufa el cable USB.")
            stepRow(2, "play.circle", "Abre PasaFotos en el PC y pulsa «Buscar»: se conecta por Wi-Fi o por USB.")
            stepRow(3, "checklist", "Elige fotos o videos y el nivel de análisis: Ligero, Normal o Estricto.")
            stepRow(4, "checkmark.shield", "El PC descarga cada archivo, comprueba su SHA-256 y lo reintenta si algo falla.")
            Divider()
            VStack(alignment: .leading, spacing: 6) {
                Text("Niveles de análisis")
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(.secondary)
                levelRow("Ligero", "Contenedor, cabeceras y muestras iniciales de video y audio.")
                levelRow("Normal", "Decodifica el video y el audio completos: frames, saturación, silencios.")
                levelRow("Estricto", "Además: clics, offset DC, silencios internos, desfase A/V y huecos de frames.")
            }
        }
        .padding(18)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            Color(.secondarySystemGroupedBackground),
            in: RoundedRectangle(cornerRadius: 20, style: .continuous)
        )
    }

    private func stepRow(_ number: Int, _ symbol: String, _ text: String) -> some View {
        HStack(alignment: .top, spacing: 12) {
            ZStack {
                Circle()
                    .fill(Color.accentColor.opacity(0.14))
                    .frame(width: 28, height: 28)
                Image(systemName: symbol)
                    .font(.system(size: 13, weight: .semibold))
                    .foregroundStyle(Color.accentColor)
            }
            Text(text)
                .font(.footnote)
                .foregroundStyle(.primary)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
        }
    }

    private func levelRow(_ name: String, _ description: String) -> some View {
        HStack(alignment: .top, spacing: 8) {
            Text(name)
                .font(.caption.weight(.semibold))
                .frame(width: 64, alignment: .leading)
            Text(description)
                .font(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
        }
    }

    // MARK: - Actividad

    private var logCard: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Actividad")
                .font(.subheadline.weight(.semibold))
            ForEach(Array(model.logs.prefix(6)), id: \.self) { line in
                Text(line)
                    .font(.system(.caption2, design: .monospaced))
                    .foregroundStyle(.secondary)
                    .lineLimit(2)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
        }
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(
            Color(.secondarySystemGroupedBackground),
            in: RoundedRectangle(cornerRadius: 20, style: .continuous)
        )
    }

    private var footer: some View {
        HStack(alignment: .top, spacing: 8) {
            Image(systemName: "info.circle")
                .font(.caption)
            Text("Mantén PasaFotos abierta durante la transferencia. Si bloqueas el iPhone, iOS suspende la conexión; la descarga en curso tiene unos segundos para terminar. Los archivos se guardan en la carpeta temporal dentro de la app, nunca en iCloud.")
                .font(.caption2)
                .fixedSize(horizontal: false, vertical: true)
        }
        .foregroundStyle(.secondary)
        .padding(.horizontal, 6)
    }
}
