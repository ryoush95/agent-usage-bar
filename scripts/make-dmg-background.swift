#!/usr/bin/env swift
import AppKit
import CoreGraphics
import CoreText
import Foundation
import ImageIO
import UniformTypeIdentifiers

// MARK: - Helpers

let sRGB = CGColorSpace(name: CGColorSpace.sRGB)!

func color(hex: UInt32, alpha: CGFloat = 1.0) -> CGColor {
    let r = CGFloat((hex >> 16) & 0xFF) / 255.0
    let g = CGFloat((hex >> 8) & 0xFF) / 255.0
    let b = CGFloat(hex & 0xFF) / 255.0
    return CGColor(colorSpace: sRGB, components: [r, g, b, alpha])!
}

/// Crisp 4-pointed sparkle star matching the AppIcon motif.
func makeSparklePath(center: CGPoint, outerRadius: CGFloat, waistFactor: CGFloat = 0.12) -> CGPath {
    let path = CGMutablePath()
    let cx = center.x
    let cy = center.y
    let r = outerRadius
    let w = outerRadius * waistFactor

    path.move(to: CGPoint(x: cx, y: cy + r))
    path.addQuadCurve(to: CGPoint(x: cx + r, y: cy), control: CGPoint(x: cx + w, y: cy + w))
    path.addQuadCurve(to: CGPoint(x: cx, y: cy - r), control: CGPoint(x: cx + w, y: cy - w))
    path.addQuadCurve(to: CGPoint(x: cx - r, y: cy), control: CGPoint(x: cx - w, y: cy - w))
    path.addQuadCurve(to: CGPoint(x: cx, y: cy + r), control: CGPoint(x: cx - w, y: cy + w))
    path.closeSubpath()
    return path
}

func renderBackground(logicalWidth: Int, logicalHeight: Int, scale: Int, outputPath: String) throws {
    let pixelWidth = logicalWidth * scale
    let pixelHeight = logicalHeight * scale
    let w = CGFloat(logicalWidth)
    let h = CGFloat(logicalHeight)

    guard let ctx = CGContext(
        data: nil,
        width: pixelWidth,
        height: pixelHeight,
        bitsPerComponent: 8,
        bytesPerRow: 0,
        space: sRGB,
        bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
    ) else {
        fputs("Failed to create CGContext\n", stderr)
        exit(1)
    }

    ctx.setAllowsAntialiasing(true)
    ctx.setShouldAntialias(true)
    ctx.setAllowsFontSmoothing(true)
    ctx.setShouldSmoothFonts(true)
    ctx.interpolationQuality = .high

    // Scale into logical points (660 x 400), CoreGraphics origin is bottom-left
    ctx.scaleBy(x: CGFloat(scale), y: CGFloat(scale))

    // Helper to convert top-down visual Y coordinate to bottom-up CG Y coordinate
    func cgY(_ topY: CGFloat) -> CGFloat { h - topY }

    // Visual centers of the 128px icons when Finder places them at {180, 128} and {480, 128}
    let leftX: CGFloat = 180
    let rightX: CGFloat = 480
    let iconCenterTopY: CGFloat = 172
    let iconCenterY = cgY(iconCenterTopY)

    // 1. Deep navy -> indigo -> royal purple gradient matching AppIcon.png
    let bgColors = [
        color(hex: 0x0C132E), // Deep midnight navy (top-left)
        color(hex: 0x191B4C), // Rich indigo (center)
        color(hex: 0x3A1B66)  // Deep royal purple (bottom-right)
    ] as CFArray
    let bgGradient = CGGradient(colorsSpace: sRGB, colors: bgColors, locations: [0.0, 0.52, 1.0])!
    ctx.drawLinearGradient(
        bgGradient,
        start: CGPoint(x: 0, y: h),
        end: CGPoint(x: w, y: 0),
        options: [.drawsBeforeStartLocation, .drawsAfterEndLocation]
    )

    // 2. Subtle atmospheric radial glows behind both icon slots
    let leftGlowColors = [
        CGColor(colorSpace: sRGB, components: [0.36, 0.32, 0.80, 0.22])!,
        CGColor(colorSpace: sRGB, components: [0.20, 0.18, 0.52, 0.0])!
    ] as CFArray
    let leftGlow = CGGradient(colorsSpace: sRGB, colors: leftGlowColors, locations: [0.0, 1.0])!
    ctx.drawRadialGradient(
        leftGlow,
        startCenter: CGPoint(x: leftX, y: iconCenterY),
        startRadius: 0,
        endCenter: CGPoint(x: leftX, y: iconCenterY),
        endRadius: 170,
        options: [.drawsBeforeStartLocation]
    )

    let rightGlowColors = [
        CGColor(colorSpace: sRGB, components: [0.30, 0.50, 0.95, 0.20])!,
        CGColor(colorSpace: sRGB, components: [0.22, 0.25, 0.65, 0.0])!
    ] as CFArray
    let rightGlow = CGGradient(colorsSpace: sRGB, colors: rightGlowColors, locations: [0.0, 1.0])!
    ctx.drawRadialGradient(
        rightGlow,
        startCenter: CGPoint(x: rightX, y: iconCenterY),
        startRadius: 0,
        endCenter: CGPoint(x: rightX, y: iconCenterY),
        endRadius: 170,
        options: [.drawsBeforeStartLocation]
    )

    // Subtle dark vignette around edges for depth
    let vignetteColors = [
        CGColor(colorSpace: sRGB, components: [0.02, 0.02, 0.08, 0.0])!,
        CGColor(colorSpace: sRGB, components: [0.02, 0.02, 0.08, 0.32])!
    ] as CFArray
    let vignette = CGGradient(colorsSpace: sRGB, colors: vignetteColors, locations: [0.55, 1.0])!
    ctx.drawRadialGradient(
        vignette,
        startCenter: CGPoint(x: w * 0.5, y: h * 0.54),
        startRadius: 0,
        endCenter: CGPoint(x: w * 0.5, y: h * 0.54),
        endRadius: w * 0.65,
        options: [.drawsAfterEndLocation]
    )

    // 3. Delicate decorative ambient sparkles in upper corners (echoing AppIcon)
    let sparkles: [(x: CGFloat, y: CGFloat, r: CGFloat, a: CGFloat)] = [
        (596, 56, 10.5, 0.45),
        (618, 80, 5.5, 0.26),
        (66, 62, 6.5, 0.22),
    ]
    for s in sparkles {
        let sp = makeSparklePath(center: CGPoint(x: s.x, y: cgY(s.y)), outerRadius: s.r)
        ctx.saveGState()
        ctx.addPath(sp)
        ctx.setFillColor(CGColor(colorSpace: sRGB, components: [1, 1, 1, s.a])!)
        ctx.fillPath()
        ctx.restoreGState()
    }

    // 4. Subtle frosted drop-zone ring around the right Applications icon
    let dropZoneSize: CGFloat = 144
    let dropZoneRect = CGRect(
        x: rightX - dropZoneSize / 2,
        y: iconCenterY - dropZoneSize / 2,
        width: dropZoneSize,
        height: dropZoneSize
    )
    let dropZonePath = CGPath(roundedRect: dropZoneRect, cornerWidth: 30, cornerHeight: 30, transform: nil)
    ctx.saveGState()
    ctx.addPath(dropZonePath)
    ctx.setFillColor(CGColor(colorSpace: sRGB, components: [1.0, 1.0, 1.0, 0.045])!)
    ctx.fillPath()
    ctx.addPath(dropZonePath)
    ctx.setStrokeColor(CGColor(colorSpace: sRGB, components: [1.0, 1.0, 1.0, 0.18])!)
    ctx.setLineWidth(1.5)
    ctx.setLineDash(phase: 0, lengths: [6, 5])
    ctx.strokePath()
    ctx.restoreGState()

    // 5. Frosted translucent label backing pills under both icons
    // Mid-tone lavender-slate tint ensures crisp contrast for both Light Mode (black) and Dark Mode (white) Finder labels.
    let labelCenterTopY: CGFloat = 255
    let labelCenterY = cgY(labelCenterTopY)
    let labelPillW: CGFloat = 108
    let labelPillH: CGFloat = 24
    for cx in [leftX, rightX] {
        let rect = CGRect(
            x: cx - labelPillW / 2,
            y: labelCenterY - labelPillH / 2,
            width: labelPillW,
            height: labelPillH
        )
        let path = CGPath(roundedRect: rect, cornerWidth: labelPillH / 2, cornerHeight: labelPillH / 2, transform: nil)
        ctx.saveGState()
        ctx.addPath(path)
        ctx.setFillColor(CGColor(colorSpace: sRGB, components: [0.80, 0.84, 1.0, 0.44])!)
        ctx.fillPath()
        ctx.addPath(path)
        ctx.setStrokeColor(CGColor(colorSpace: sRGB, components: [1.0, 1.0, 1.0, 0.22])!)
        ctx.setLineWidth(1.0)
        ctx.strokePath()
        ctx.restoreGState()
    }

    // 6. Center drag-and-drop arrow aligned with the visual center of both icons
    let arrowStartX: CGFloat = 290
    let arrowEndX: CGFloat = 370
    let headLength: CGFloat = 19
    let headHalfHeight: CGFloat = 18

    let arrowGlowColors = [
        CGColor(colorSpace: sRGB, components: [0.68, 0.78, 1.0, 0.26])!,
        CGColor(colorSpace: sRGB, components: [0.45, 0.55, 1.0, 0.0])!
    ] as CFArray
    let arrowGlow = CGGradient(colorsSpace: sRGB, colors: arrowGlowColors, locations: [0.0, 1.0])!
    ctx.drawRadialGradient(
        arrowGlow,
        startCenter: CGPoint(x: 332, y: iconCenterY),
        startRadius: 0,
        endCenter: CGPoint(x: 332, y: iconCenterY),
        endRadius: 68,
        options: [.drawsBeforeStartLocation]
    )

    // Subtle trailing motion dots suggesting drag left -> right
    let dotXs: [(x: CGFloat, r: CGFloat, a: CGFloat)] = [
        (271, 2.2, 0.26),
        (280, 2.6, 0.45),
    ]
    for dot in dotXs {
        ctx.saveGState()
        ctx.setFillColor(CGColor(colorSpace: sRGB, components: [1, 1, 1, dot.a])!)
        ctx.fillEllipse(in: CGRect(x: dot.x - dot.r, y: iconCenterY - dot.r, width: dot.r * 2, height: dot.r * 2))
        ctx.restoreGState()
    }

    // Horizontal arrow shaft with soft left-to-right gradient
    ctx.saveGState()
    let shaftPath = CGMutablePath()
    shaftPath.move(to: CGPoint(x: arrowStartX, y: iconCenterY))
    shaftPath.addLine(to: CGPoint(x: arrowEndX - 3, y: iconCenterY))

    let strokedShaft = shaftPath.copy(
        strokingWithWidth: 4.5,
        lineCap: .round,
        lineJoin: .round,
        miterLimit: 4
    )
    ctx.addPath(strokedShaft)
    ctx.clip()
    let shaftColors = [
        CGColor(colorSpace: sRGB, components: [0.85, 0.90, 1.0, 0.55])!,
        CGColor(colorSpace: sRGB, components: [1.0, 1.0, 1.0, 0.96])!
    ] as CFArray
    let shaftGrad = CGGradient(colorsSpace: sRGB, colors: shaftColors, locations: [0.0, 1.0])!
    ctx.drawLinearGradient(
        shaftGrad,
        start: CGPoint(x: arrowStartX, y: iconCenterY),
        end: CGPoint(x: arrowEndX, y: iconCenterY),
        options: []
    )
    ctx.restoreGState()

    // Arrowhead chevron
    ctx.saveGState()
    ctx.setShadow(
        offset: CGSize(width: 0, height: -2),
        blur: 8,
        color: CGColor(colorSpace: sRGB, components: [0.40, 0.55, 1.0, 0.45])!
    )
    let headPath = CGMutablePath()
    headPath.move(to: CGPoint(x: arrowEndX - headLength, y: iconCenterY + headHalfHeight))
    headPath.addLine(to: CGPoint(x: arrowEndX, y: iconCenterY))
    headPath.addLine(to: CGPoint(x: arrowEndX - headLength, y: iconCenterY - headHalfHeight))
    ctx.addPath(headPath)
    ctx.setStrokeColor(CGColor(colorSpace: sRGB, components: [1.0, 1.0, 1.0, 0.96])!)
    ctx.setLineWidth(4.5)
    ctx.setLineCap(.round)
    ctx.setLineJoin(.round)
    ctx.strokePath()
    ctx.restoreGState()

    // 7. Subtle 3-color brand accent bar above the bottom instruction (Claude / Codex / Gemini)
    let accentY = cgY(298)
    let accentBarW: CGFloat = 20
    let accentBarH: CGFloat = 3.5
    let accentGap: CGFloat = 6
    let accentTotalW = accentBarW * 3 + accentGap * 2
    let accentStartX = (w - accentTotalW) / 2
    let brandHexes: [UInt32] = [0xD97757, 0x339E85, 0x4D80F2]
    for (i, hex) in brandHexes.enumerated() {
        let rx = accentStartX + CGFloat(i) * (accentBarW + accentGap)
        let barRect = CGRect(x: rx, y: accentY, width: accentBarW, height: accentBarH)
        let barPath = CGPath(roundedRect: barRect, cornerWidth: 1.75, cornerHeight: 1.75, transform: nil)
        ctx.saveGState()
        ctx.addPath(barPath)
        ctx.setFillColor(color(hex: hex, alpha: 0.88))
        ctx.fillPath()
        ctx.restoreGState()
    }

    // 8. Bottom instruction text: "AgentUsage를 Applications 폴더로 끌어다 놓으세요"
    let instruction = "AgentUsage를 Applications 폴더로 끌어다 놓으세요"
    let font = NSFont(name: "AppleSDGothicNeo-Medium", size: 13.5)
        ?? NSFont.systemFont(ofSize: 13.5, weight: .medium)
    let attributes: [NSAttributedString.Key: Any] = [
        .font: font,
        .foregroundColor: NSColor(srgbRed: 1.0, green: 1.0, blue: 1.0, alpha: 0.86)
    ]
    let attrString = NSAttributedString(string: instruction, attributes: attributes)
    let line = CTLineCreateWithAttributedString(attrString)
    var ascent: CGFloat = 0
    var descent: CGFloat = 0
    var leading: CGFloat = 0
    let textWidth = CGFloat(CTLineGetTypographicBounds(line, &ascent, &descent, &leading))
    let textX = (w - textWidth) / 2.0
    let textBaselineY = cgY(332)

    let pillPadX: CGFloat = 18
    let pillPadY: CGFloat = 7
    let pillRect = CGRect(
        x: textX - pillPadX,
        y: textBaselineY - descent - pillPadY,
        width: textWidth + pillPadX * 2,
        height: ascent + descent + pillPadY * 2
    )
    let pillPath = CGPath(roundedRect: pillRect, cornerWidth: pillRect.height / 2, cornerHeight: pillRect.height / 2, transform: nil)
    ctx.saveGState()
    ctx.addPath(pillPath)
    ctx.setFillColor(CGColor(colorSpace: sRGB, components: [0.04, 0.04, 0.14, 0.38])!)
    ctx.fillPath()
    ctx.addPath(pillPath)
    ctx.setStrokeColor(CGColor(colorSpace: sRGB, components: [1.0, 1.0, 1.0, 0.12])!)
    ctx.setLineWidth(1.0)
    ctx.strokePath()
    ctx.restoreGState()

    ctx.saveGState()
    ctx.textMatrix = .identity
    ctx.textPosition = CGPoint(x: textX, y: textBaselineY)
    CTLineDraw(line, ctx)
    ctx.restoreGState()

    // MARK: - Save PNG with explicit DPI metadata (72 for 1x, 144 for 2x)
    let outputURL = URL(fileURLWithPath: outputPath)
    try FileManager.default.createDirectory(at: outputURL.deletingLastPathComponent(), withIntermediateDirectories: true)

    guard let cgImage = ctx.makeImage() else {
        fputs("Failed to generate CGImage\n", stderr)
        exit(1)
    }

    guard let dest = CGImageDestinationCreateWithURL(outputURL as CFURL, UTType.png.identifier as CFString, 1, nil) else {
        fputs("Failed to create PNG destination at \(outputPath)\n", stderr)
        exit(1)
    }

    let dpi = 72 * scale
    let props: [CFString: Any] = [
        kCGImagePropertyDPIWidth: dpi,
        kCGImagePropertyDPIHeight: dpi,
        kCGImagePropertyPNGDictionary: [
            kCGImagePropertyPNGXPixelsPerMeter: Int(round(Double(dpi) / 0.0254)),
            kCGImagePropertyPNGYPixelsPerMeter: Int(round(Double(dpi) / 0.0254)),
        ]
    ]
    CGImageDestinationAddImage(dest, cgImage, props as CFDictionary)
    if !CGImageDestinationFinalize(dest) {
        fputs("Failed to finalize PNG at \(outputPath)\n", stderr)
        exit(1)
    }

    print("Generated \(outputPath) (\(pixelWidth)x\(pixelHeight) @ \(dpi)dpi)")
}

// MARK: - Entry Point

let width = 660
let height = 400
let baseDir = CommandLine.arguments.count > 1 ? CommandLine.arguments[1] : "Resources"

try renderBackground(logicalWidth: width, logicalHeight: height, scale: 1, outputPath: "\(baseDir)/dmg-background.png")
try renderBackground(logicalWidth: width, logicalHeight: height, scale: 2, outputPath: "\(baseDir)/dmg-background@2x.png")
