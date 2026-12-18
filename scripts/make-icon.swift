#!/usr/bin/env swift
import CoreGraphics
import Foundation
import ImageIO
import SwiftUI
import UniformTypeIdentifiers

// MARK: - Helpers

func color(hex: UInt32, alpha: CGFloat = 1.0) -> CGColor {
    let r = CGFloat((hex >> 16) & 0xFF) / 255.0
    let g = CGFloat((hex >> 8) & 0xFF) / 255.0
    let b = CGFloat(hex & 0xFF) / 255.0
    return CGColor(colorSpace: CGColorSpace(name: CGColorSpace.sRGB)!, components: [r, g, b, alpha])!
}

/// Native macOS 11+ continuous-corner squircle path using SwiftUI's continuous RoundedRectangle geometry.
func makeMacOSSquirclePath(rect: CGRect, cornerRadius: CGFloat) -> CGPath {
    RoundedRectangle(cornerRadius: cornerRadius, style: .continuous)
        .path(in: rect)
        .cgPath
}

/// Crisp 4-pointed sparkle star with concave Bezier curves.
func makeSparklePath(center: CGPoint, outerRadius: CGFloat, waistFactor: CGFloat = 0.11) -> CGPath {
    let path = CGMutablePath()
    let cx = center.x
    let cy = center.y
    let r = outerRadius
    let w = outerRadius * waistFactor

    let top = CGPoint(x: cx, y: cy + r)
    let right = CGPoint(x: cx + r, y: cy)
    let bottom = CGPoint(x: cx, y: cy - r)
    let left = CGPoint(x: cx - r, y: cy)

    path.move(to: top)
    path.addQuadCurve(to: right, control: CGPoint(x: cx + w, y: cy + w))
    path.addQuadCurve(to: bottom, control: CGPoint(x: cx + w, y: cy - w))
    path.addQuadCurve(to: left, control: CGPoint(x: cx - w, y: cy - w))
    path.addQuadCurve(to: top, control: CGPoint(x: cx - w, y: cy + w))
    path.closeSubpath()
    return path
}

func drawBar(
    in ctx: CGContext,
    rect: CGRect,
    cornerRadius: CGFloat,
    topHex: UInt32,
    midHex: UInt32,
    bottomHex: UInt32
) {
    let barPath = CGPath(roundedRect: rect, cornerWidth: cornerRadius, cornerHeight: cornerRadius, transform: nil)
    let colorSpace = CGColorSpace(name: CGColorSpace.sRGB)!

    // Soft drop shadow behind bar
    ctx.saveGState()
    ctx.setShadow(
        offset: CGSize(width: 0, height: -10),
        blur: 22,
        color: CGColor(colorSpace: colorSpace, components: [0.02, 0.02, 0.08, 0.50])!
    )
    ctx.addPath(barPath)
    ctx.setFillColor(color(hex: midHex))
    ctx.fillPath()
    ctx.restoreGState()

    // Gradient fill inside bar (subtle top highlight, exact brand hex at core, deeper base)
    ctx.saveGState()
    ctx.addPath(barPath)
    ctx.clip()

    let colors = [color(hex: topHex), color(hex: midHex), color(hex: bottomHex)] as CFArray
    let locations: [CGFloat] = [0.0, 0.45, 1.0]
    let gradient = CGGradient(colorsSpace: colorSpace, colors: colors, locations: locations)!
    ctx.drawLinearGradient(
        gradient,
        start: CGPoint(x: rect.midX, y: rect.maxY),
        end: CGPoint(x: rect.midX, y: rect.minY),
        options: []
    )

    // Subtle specular sheen along the upper portion of the bar
    let sheenHeight = rect.width * 0.65
    let sheenColors = [
        CGColor(colorSpace: colorSpace, components: [1, 1, 1, 0.22])!,
        CGColor(colorSpace: colorSpace, components: [1, 1, 1, 0.0])!
    ] as CFArray
    let sheenGradient = CGGradient(colorsSpace: colorSpace, colors: sheenColors, locations: [0.0, 1.0])!
    ctx.drawLinearGradient(
        sheenGradient,
        start: CGPoint(x: rect.midX, y: rect.maxY),
        end: CGPoint(x: rect.midX, y: rect.maxY - sheenHeight),
        options: []
    )

    // Subtle crisp inner edge rim
    ctx.addPath(barPath)
    ctx.setStrokeColor(CGColor(colorSpace: colorSpace, components: [1, 1, 1, 0.18])!)
    ctx.setLineWidth(3.0)
    ctx.strokePath()
    ctx.restoreGState()
}

// MARK: - Main Rendering

let canvasSize = 1024
let sizeF = CGFloat(canvasSize)
let colorSpace = CGColorSpace(name: CGColorSpace.sRGB)!

guard let ctx = CGContext(
    data: nil,
    width: canvasSize,
    height: canvasSize,
    bitsPerComponent: 8,
    bytesPerRow: 0,
    space: colorSpace,
    bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue
) else {
    fputs("Failed to create CGContext\n", stderr)
    exit(1)
}

ctx.setAllowsAntialiasing(true)
ctx.setShouldAntialias(true)
ctx.interpolationQuality = .high

// Clear transparent outer margin
ctx.clear(CGRect(x: 0, y: 0, width: sizeF, height: sizeF))

// Standard macOS 11+ icon body: 824x824 centered inside 1024x1024, continuous corner radius ~22.5% (185.4px)
let bodyInset: CGFloat = 100.0
let bodySize: CGFloat = 824.0
let bodyRect = CGRect(x: bodyInset, y: bodyInset, width: bodySize, height: bodySize)
let squircleRadius: CGFloat = 185.4
let squirclePath = makeMacOSSquirclePath(rect: bodyRect, cornerRadius: squircleRadius)

// 1. Soft macOS-style drop shadow in the outer transparent margin
ctx.saveGState()
ctx.setShadow(
    offset: CGSize(width: 0, height: -12),
    blur: 24,
    color: CGColor(colorSpace: colorSpace, components: [0.03, 0.02, 0.10, 0.34])!
)
ctx.addPath(squirclePath)
ctx.setFillColor(color(hex: 0x161938))
ctx.fillPath()
ctx.restoreGState()

// 2. Clipped icon body
ctx.saveGState()
ctx.addPath(squirclePath)
ctx.clip()

// Deep navy -> indigo -> royal purple diagonal gradient
let bgColors = [
    color(hex: 0x0D1533), // Deep midnight navy (top-left)
    color(hex: 0x1B1D52), // Rich indigo (center)
    color(hex: 0x3D1D6B)  // Deep royal purple (bottom-right)
] as CFArray
let bgGradient = CGGradient(colorsSpace: colorSpace, colors: bgColors, locations: [0.0, 0.50, 1.0])!
ctx.drawLinearGradient(
    bgGradient,
    start: CGPoint(x: bodyRect.minX, y: bodyRect.maxY),
    end: CGPoint(x: bodyRect.maxX, y: bodyRect.minY),
    options: [.drawsBeforeStartLocation, .drawsAfterEndLocation]
)

// Subtle ambient radial glow in upper-right to add atmospheric depth
let ambientColors = [
    CGColor(colorSpace: colorSpace, components: [0.50, 0.36, 0.92, 0.24])!,
    CGColor(colorSpace: colorSpace, components: [0.25, 0.20, 0.60, 0.0])!
] as CFArray
let ambientGradient = CGGradient(colorsSpace: colorSpace, colors: ambientColors, locations: [0.0, 1.0])!
ctx.drawRadialGradient(
    ambientGradient,
    startCenter: CGPoint(x: 640, y: 675),
    startRadius: 0,
    endCenter: CGPoint(x: 640, y: 675),
    endRadius: 460,
    options: [.drawsBeforeStartLocation]
)

// Subtle dark vignette at the bottom for grounded contrast behind the bars
let bottomShadowColors = [
    CGColor(colorSpace: colorSpace, components: [0.03, 0.02, 0.10, 0.30])!,
    CGColor(colorSpace: colorSpace, components: [0.03, 0.02, 0.10, 0.0])!
] as CFArray
let bottomShadowGradient = CGGradient(colorsSpace: colorSpace, colors: bottomShadowColors, locations: [0.0, 1.0])!
ctx.drawLinearGradient(
    bottomShadowGradient,
    start: CGPoint(x: bodyRect.midX, y: bodyRect.minY),
    end: CGPoint(x: bodyRect.midX, y: bodyRect.midY - 60),
    options: []
)

// 3. Three vertical usage bars (bold proportions so silhouette stays clear down to 16px)
let barWidth: CGFloat = 134.0
let barGap: CGFloat = 56.0
let totalBarsWidth = barWidth * 3.0 + barGap * 2.0
let startX = (sizeF - totalBarsWidth) / 2.0
let baselineY: CGFloat = 232.0
let barCornerRadius: CGFloat = 38.0

// Bar 1: Claude (#D97757) - medium-tall
drawBar(
    in: ctx,
    rect: CGRect(x: startX, y: baselineY, width: barWidth, height: 356.0),
    cornerRadius: barCornerRadius,
    topHex: 0xE68A6C,
    midHex: 0xD97757,
    bottomHex: 0xBA5B3D
)

// Bar 2: Codex (#339E85) - tallest
drawBar(
    in: ctx,
    rect: CGRect(x: startX + barWidth + barGap, y: baselineY, width: barWidth, height: 492.0),
    cornerRadius: barCornerRadius,
    topHex: 0x45B59B,
    midHex: 0x339E85,
    bottomHex: 0x247E69
)

// Bar 3: Gemini (#4D80F2) - shorter, leaving clean negative space above for the sparkle
drawBar(
    in: ctx,
    rect: CGRect(x: startX + (barWidth + barGap) * 2.0, y: baselineY, width: barWidth, height: 274.0),
    cornerRadius: barCornerRadius,
    topHex: 0x6A98FF,
    midHex: 0x4D80F2,
    bottomHex: 0x3664CF
)

// 4. Small white 4-pointed sparkle in the upper-right
let sparkleCenter = CGPoint(x: startX + (barWidth + barGap) * 2.0 + barWidth * 0.56, y: 718.0)
let sparkleRadius: CGFloat = 68.0

// Soft luminous glow behind sparkle
let glowColors = [
    CGColor(colorSpace: colorSpace, components: [1.0, 1.0, 1.0, 0.46])!,
    CGColor(colorSpace: colorSpace, components: [0.80, 0.88, 1.0, 0.12])!,
    CGColor(colorSpace: colorSpace, components: [0.60, 0.70, 1.0, 0.0])!
] as CFArray
let glowGradient = CGGradient(colorsSpace: colorSpace, colors: glowColors, locations: [0.0, 0.45, 1.0])!
ctx.drawRadialGradient(
    glowGradient,
    startCenter: sparkleCenter,
    startRadius: 0,
    endCenter: sparkleCenter,
    endRadius: sparkleRadius * 1.5,
    options: [.drawsBeforeStartLocation]
)

// Crisp white sparkle body
let sparklePath = makeSparklePath(center: sparkleCenter, outerRadius: sparkleRadius, waistFactor: 0.11)
ctx.saveGState()
ctx.addPath(sparklePath)
ctx.setFillColor(CGColor(colorSpace: colorSpace, components: [1.0, 1.0, 1.0, 0.99])!)
ctx.fillPath()
ctx.restoreGState()

// Subtle inner rim highlight on the squircle for native macOS tactile polish
ctx.saveGState()
let innerRect = bodyRect.insetBy(dx: 2.0, dy: 2.0)
let innerSquircle = makeMacOSSquirclePath(rect: innerRect, cornerRadius: squircleRadius - 2.0)
ctx.addPath(innerSquircle)
ctx.setStrokeColor(CGColor(colorSpace: colorSpace, components: [1.0, 1.0, 1.0, 0.14])!)
ctx.setLineWidth(4.0)
ctx.strokePath()
ctx.restoreGState()

ctx.restoreGState() // End squircle clip

// MARK: - Save PNG

let outputPath: String
if CommandLine.arguments.count > 1 {
    outputPath = CommandLine.arguments[1]
} else {
    outputPath = "Resources/AppIcon.png"
}

let outputURL = URL(fileURLWithPath: outputPath)
let dirURL = outputURL.deletingLastPathComponent()
try FileManager.default.createDirectory(at: dirURL, withIntermediateDirectories: true)

guard let cgImage = ctx.makeImage() else {
    fputs("Failed to generate CGImage\n", stderr)
    exit(1)
}

guard let dest = CGImageDestinationCreateWithURL(outputURL as CFURL, UTType.png.identifier as CFString, 1, nil) else {
    fputs("Failed to create image destination at \(outputPath)\n", stderr)
    exit(1)
}

CGImageDestinationAddImage(dest, cgImage, nil)
if !CGImageDestinationFinalize(dest) {
    fputs("Failed to finalize PNG at \(outputPath)\n", stderr)
    exit(1)
}

print("Generated \(outputPath) (\(canvasSize)x\(canvasSize))")
