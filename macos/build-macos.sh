#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUT_DIR="${1:-$SCRIPT_DIR/../publish-macos}"
WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT

APP_BUNDLE="$OUT_DIR/AppleMusicDC.app"
CONTENTS_DIR="$APP_BUNDLE/Contents"
MACOS_DIR="$CONTENTS_DIR/MacOS"
RES_DIR="$CONTENTS_DIR/Resources"

rm -rf "$OUT_DIR"
mkdir -p "$MACOS_DIR" "$RES_DIR"

cat > "$WORK_DIR/gen_icon.swift" << 'EOF'
import AppKit
import Foundation

let iconsetPath = CommandLine.arguments[1]
try FileManager.default.createDirectory(atPath: iconsetPath, withIntermediateDirectories: true)

func renderPng(size: Int, to path: String) throws {
    guard let rep = NSBitmapImageRep(
        bitmapDataPlanes: nil,
        pixelsWide: size,
        pixelsHigh: size,
        bitsPerSample: 8,
        samplesPerPixel: 4,
        hasAlpha: true,
        isPlanar: false,
        colorSpaceName: .deviceRGB,
        bytesPerRow: 0,
        bitsPerPixel: 0
    ) else { return }

    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)

    let s = CGFloat(size)
    let pad = s * 0.04
    let box = s - 2 * pad
    let radius = box * 0.225
    let rect = NSRect(x: pad, y: pad, width: box, height: box)
    let bgPath = NSBezierPath(roundedRect: rect, xRadius: radius, yRadius: radius)

    let c1 = NSColor(calibratedRed: 252.0 / 255.0, green: 60.0 / 255.0, blue: 68.0 / 255.0, alpha: 1.0)
    let c2 = NSColor(calibratedRed: 214.0 / 255.0, green: 19.0 / 255.0, blue: 79.0 / 255.0, alpha: 1.0)
    NSGradient(starting: c1, ending: c2)?.draw(in: bgPath, angle: -45)

    NSColor.white.setFill()
    let stemW = max(1.4, s * 0.068)
    let headRx = s * 0.112
    let headRy = s * 0.084

    let lx = s * 0.34
    let ly = s * (1.0 - 0.695)
    let rx = s * 0.675
    let ry = s * (1.0 - 0.635)

    func drawHead(cx: CGFloat, cy: CGFloat) {
        var xform = AffineTransform()
        xform.translate(x: cx, y: cy)
        xform.rotate(byDegrees: 18)
        let oval = NSBezierPath(ovalIn: NSRect(x: -headRx, y: -headRy, width: headRx * 2, height: headRy * 2))
        oval.transform(using: xform)
        oval.fill()
    }

    drawHead(cx: lx, cy: ly)
    drawHead(cx: rx, cy: ry)

    let stem1X = lx + headRx * 0.62
    let stem1Top = s * (1.0 - 0.275)
    let stem2X = rx + headRx * 0.62
    let stem2Top = s * (1.0 - 0.215)

    NSBezierPath(rect: NSRect(x: stem1X - stemW / 2, y: ly, width: stemW, height: stem1Top - ly)).fill()
    NSBezierPath(rect: NSRect(x: stem2X - stemW / 2, y: ry, width: stemW, height: stem2Top - ry)).fill()

    let beamH = max(2.2, s * 0.105)
    let beam = NSBezierPath()
    beam.move(to: NSPoint(x: stem1X - stemW / 2, y: stem1Top))
    beam.line(to: NSPoint(x: stem2X + stemW / 2, y: stem2Top))
    beam.line(to: NSPoint(x: stem2X + stemW / 2, y: stem2Top - beamH))
    beam.line(to: NSPoint(x: stem1X - stemW / 2, y: stem1Top - beamH))
    beam.close()
    beam.fill()

    NSGraphicsContext.restoreGraphicsState()

    if let png = rep.representation(using: .png, properties: [:]) {
        try png.write(to: URL(fileURLWithPath: path))
    }
}

let specs: [(Int, String)] = [
    (16, "icon_16x16.png"),
    (32, "icon_16x16@2x.png"),
    (32, "icon_32x32.png"),
    (64, "icon_32x32@2x.png"),
    (128, "icon_128x128.png"),
    (256, "icon_128x128@2x.png"),
    (256, "icon_256x256.png"),
    (512, "icon_256x256@2x.png"),
    (512, "icon_512x512.png")
]

for (sz, name) in specs {
    try renderPng(size: sz, to: "\(iconsetPath)/\(name)")
}
EOF

ICONSET_DIR="$WORK_DIR/AppIcon.iconset"
swift "$WORK_DIR/gen_icon.swift" "$ICONSET_DIR"
iconutil -c icns "$ICONSET_DIR" -o "$RES_DIR/AppIcon.icns"

SOURCES=("$SCRIPT_DIR"/Sources/*.swift)

swiftc -O -parse-as-library \
    -target arm64-apple-macos13.0 \
    "${SOURCES[@]}" \
    -o "$WORK_DIR/AppleMusicDC-arm64"

swiftc -O -parse-as-library \
    -target x86_64-apple-macos13.0 \
    "${SOURCES[@]}" \
    -o "$WORK_DIR/AppleMusicDC-x86_64"

lipo -create \
    "$WORK_DIR/AppleMusicDC-arm64" \
    "$WORK_DIR/AppleMusicDC-x86_64" \
    -output "$MACOS_DIR/AppleMusicDC"

strip -x "$MACOS_DIR/AppleMusicDC"
chmod +x "$MACOS_DIR/AppleMusicDC"
cp "$SCRIPT_DIR/Info.plist" "$CONTENTS_DIR/Info.plist"

codesign --force --deep --sign - "$APP_BUNDLE"
ditto -c -k --sequesterRsrc --keepParent "$APP_BUNDLE" "$OUT_DIR/AppleMusicDC-macOS.zip"
