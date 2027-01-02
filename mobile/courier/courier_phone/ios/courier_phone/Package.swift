// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "courier_phone",
    platforms: [
        .iOS("15.0")
    ],
    products: [
        .library(name: "courier-phone", targets: ["courier_phone"])
    ],
    dependencies: [
        .package(name: "FlutterFramework", path: "../FlutterFramework")
    ],
    targets: [
        .target(
            name: "courier_phone",
            dependencies: [
                .product(name: "FlutterFramework", package: "FlutterFramework")
            ],
            resources: [
                .process("PrivacyInfo.xcprivacy")
            ]
        )
    ]
)
