import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

guard CommandLine.arguments.count == 4 else {
    fatalError("Usage: make-icon.swift <source.png> <output.iconset> <menu-bar.png>")
}

let sourceURL = URL(fileURLWithPath: CommandLine.arguments[1])
let iconset = URL(fileURLWithPath: CommandLine.arguments[2], isDirectory: true)
let menuBarURL = URL(fileURLWithPath: CommandLine.arguments[3])
guard let source = CGImageSourceCreateWithURL(sourceURL as CFURL, nil),
      let artwork = CGImageSourceCreateImageAtIndex(source, 0, nil),
      artwork.width == artwork.height, artwork.width >= 1024 else {
    fatalError("The source icon must be square and at least 1024 pixels wide.")
}

try FileManager.default.createDirectory(at: iconset, withIntermediateDirectories: true)

let colorSpace = CGColorSpace(name: CGColorSpace.sRGB)!
let bitmapInfo = CGImageAlphaInfo.premultipliedLast.rawValue | CGBitmapInfo.byteOrder32Big.rawValue

func makeBitmap(width: Int, height: Int) -> CGContext {
    guard let bitmap = CGContext(data: nil, width: width, height: height, bitsPerComponent: 8,
                                 bytesPerRow: 0, space: colorSpace, bitmapInfo: bitmapInfo) else {
        fatalError("Could not allocate the icon bitmap.")
    }
    bitmap.interpolationQuality = .high
    return bitmap
}

func writePNG(_ image: CGImage, to url: URL) {
    guard let destination = CGImageDestinationCreateWithURL(url as CFURL, UTType.png.identifier as CFString, 1, nil) else {
        fatalError("Could not open \(url.lastPathComponent) for writing.")
    }
    CGImageDestinationAddImage(destination, image, nil)
    guard CGImageDestinationFinalize(destination) else { fatalError("Could not write \(url.lastPathComponent).") }
}

// The selected artwork has faint alpha speckle beyond its tile. Keep the original
// colors, texture and silhouette, clearing coverage at or below six percent.
let appBitmap = makeBitmap(width: artwork.width, height: artwork.height)
appBitmap.draw(artwork, in: CGRect(x: 0, y: 0, width: artwork.width, height: artwork.height))
guard let appPixels = appBitmap.data?.assumingMemoryBound(to: UInt8.self) else {
    fatalError("Could not read the app icon bitmap.")
}
for row in 0..<artwork.height {
    for column in 0..<artwork.width {
        let pixel = appPixels.advanced(by: row * appBitmap.bytesPerRow + column * 4)
        if pixel[3] <= 16 {
            pixel[0] = 0
            pixel[1] = 0
            pixel[2] = 0
            pixel[3] = 0
        }
    }
}
guard let appArtwork = appBitmap.makeImage() else { fatalError("Could not prepare the app icon.") }

for size in [16, 32, 128, 256, 512] {
    for scale in [1, 2] {
        let width = size * scale
        let bitmap = makeBitmap(width: width, height: width)
        bitmap.draw(appArtwork, in: CGRect(x: 0, y: 0, width: width, height: width))
        guard let image = bitmap.makeImage() else {
            fatalError("Could not resize the app icon to \(width) pixels.")
        }
        let filename = "icon_\(size)x\(size)\(scale == 2 ? "@2x" : "").png"
        writePNG(image, to: iconset.appendingPathComponent(filename))
    }
}

// The ink sits on a light tile. This inset includes the f and excludes the outer rim.
let markBounds = CGRect(x: artwork.width * 30 / 100, y: artwork.height * 18 / 100,
                        width: artwork.width * 46 / 100, height: artwork.height * 66 / 100)
guard let mark = artwork.cropping(to: markBounds) else {
    fatalError("Could not crop the menu bar mark.")
}
let markBitmap = makeBitmap(width: mark.width, height: mark.height)
markBitmap.draw(mark, in: CGRect(x: 0, y: 0, width: mark.width, height: mark.height))
guard let markPixels = markBitmap.data?.assumingMemoryBound(to: UInt8.self) else {
    fatalError("Could not read the menu bar mask.")
}

var minX = mark.width, minY = mark.height, maxX = -1, maxY = -1

for row in 0..<mark.height {
    for column in 0..<mark.width {
        let pixel = markPixels.advanced(by: row * markBitmap.bytesPerRow + column * 4)
        let luminance = (54 * Int(pixel[0]) + 183 * Int(pixel[1]) + 19 * Int(pixel[2])) / 256
        let opacity = pixel[3] >= 234 ? UInt8(clamping: (175 - luminance) * 255 / 62) : 0
        pixel[0] = 0
        pixel[1] = 0
        pixel[2] = 0
        pixel[3] = opacity
        if opacity > 32 {
            minX = min(minX, column)
            minY = min(minY, row)
            maxX = max(maxX, column)
            maxY = max(maxY, row)
        }
    }
}

guard maxX >= minX, maxY >= minY else { fatalError("The menu bar mark contains no dark foreground.") }
let inkBounds = CGRect(x: minX, y: minY, width: maxX - minX + 1, height: maxY - minY + 1)
    .insetBy(dx: -2, dy: -2).intersection(CGRect(x: 0, y: 0, width: mark.width, height: mark.height))
guard let ink = markBitmap.makeImage()?.cropping(to: inkBounds) else {
    fatalError("Could not isolate the menu bar mark.")
}

let templateSize = 72
let templateBitmap = makeBitmap(width: templateSize, height: templateSize)
let glyphHeight: CGFloat = 64
let glyphWidth = (glyphHeight * CGFloat(ink.width) / CGFloat(ink.height)).rounded()
templateBitmap.draw(ink, in: CGRect(x: (CGFloat(templateSize) - glyphWidth) / 2,
                                    y: (CGFloat(templateSize) - glyphHeight) / 2,
                                    width: glyphWidth, height: glyphHeight))
guard let template = templateBitmap.makeImage() else { fatalError("Could not render the menu bar template.") }
writePNG(template, to: menuBarURL)
