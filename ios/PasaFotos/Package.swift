// swift-tools-version: 6.0

import PackageDescription

let package = Package(
    name: "PasaFotos",
    platforms: [
        .iOS(.v17),
    ],
    products: [
        // Un proyecto xtool debe tener exactamente un producto de tipo library,
        // que representa la app principal.
        .library(
            name: "PasaFotos",
            targets: ["PasaFotos"]
        ),
    ],
    targets: [
        .target(
            name: "PasaFotos",
            // Modo de lenguaje Swift 5: evita que las comprobaciones estrictas de
            // concurrencia de Swift 6 rompan la compilación con APIs de UIKit/AVFoundation.
            swiftSettings: [
                .swiftLanguageMode(.v5),
            ]
        ),
    ]
)
