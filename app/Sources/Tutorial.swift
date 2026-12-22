import AppKit

/// 第一次打开程序时出现的教程：一页一页点“下一步”，走完一遍以后不再自动出现，以后从菜单“帮助”里打开。
/// 说明卡片固定在画面下方同一个位置，所以可以一直点同一个地方；讲到哪个按钮，就在控制条上把它圈出来。
final class Tutorial: NSView {
    struct Page {
        var title: String, text: String
        var target: (() -> NSView?)? = nil               // 圈出哪个控件
        var tryIt = false                                // 圈出来的控件现在就可以点
        var picture = false                              // 画出 Kinect 怎么摆
        var enter: (() -> Void)? = nil                   // 翻到这一页时把画面切成什么样
    }

    private let pages: [Page], finish: (_ skipped: Bool) -> Void, strip: () -> CGFloat
    private(set) var index = 0
    private let card = NSView(), count = NSTextField(labelWithString: ""), title = NSTextField(labelWithString: ""), text = NSTextField(wrappingLabelWithString: "")
    let next = NSButton()
    private let back = NSButton(), skip = NSButton()
    private static let height: CGFloat = 148, wide: CGFloat = 740      // 卡片多高，说明文字多宽
    /// 从窗口底边到卡片上方要让出多高
    var reach: CGFloat { -bottom.constant + Tutorial.height + 14 }
    var ring: NSRect? { hole }
    /// 说明文字有没有放不下（自检用）
    var clipped: Bool {                                  // 不能问 text 自己要多高：它最多只算四行，多出来的那行它不说
        let need = (text.stringValue as NSString).boundingRect(with: NSSize(width: Tutorial.wide - 4, height: 10_000), options: .usesLineFragmentOrigin, attributes: [.font: text.font!])
        return need.height > Tutorial.height - 18 - 24 - 8 - 14 || need.width > Tutorial.wide - 4
    }
    private let blue = NSColor(srgbRed: 0.40, green: 0.76, blue: 1, alpha: 1), orange = NSColor(srgbRed: 1, green: 0.66, blue: 0.32, alpha: 1)

    /// strip：窗口模式下控制条占的高度；全屏时是 0
    init(_ pages: [Page], strip: @escaping () -> CGFloat, finish: @escaping (_ skipped: Bool) -> Void) {
        self.pages = pages; self.strip = strip; self.finish = finish
        super.init(frame: .zero)
        translatesAutoresizingMaskIntoConstraints = false
        wantsLayer = true; layerContentsRedrawPolicy = .onSetNeedsDisplay

        card.wantsLayer = true; card.translatesAutoresizingMaskIntoConstraints = false
        card.layer?.backgroundColor = NSColor(srgbRed: 0.11, green: 0.115, blue: 0.13, alpha: 0.97).cgColor
        card.layer?.cornerRadius = 14; card.layer?.borderWidth = 1; card.layer?.borderColor = NSColor(white: 1, alpha: 0.16).cgColor
        count.font = .monospacedDigitSystemFont(ofSize: 13, weight: .medium); count.textColor = NSColor(white: 1, alpha: 0.6)
        title.font = .systemFont(ofSize: 20, weight: .semibold); title.textColor = .white
        text.font = .systemFont(ofSize: 15); text.textColor = NSColor(white: 1, alpha: 0.86); text.isSelectable = false; text.maximumNumberOfLines = 4
        for (b, t, a) in [(next, "下一步", #selector(forward)), (back, "上一步", #selector(backward)), (skip, "跳过教程", #selector(stop))] {
            b.title = t; b.target = self; b.action = a; b.bezelStyle = .rounded; b.controlSize = .large; b.refusesFirstResponder = true
        }
        next.bezelColor = .controlAccentColor; next.font = .systemFont(ofSize: 15, weight: .semibold); skip.isBordered = false; skip.contentTintColor = NSColor(white: 1, alpha: 0.6)
        for v in [count, title, text, next, back, skip] { v.translatesAutoresizingMaskIntoConstraints = false; card.addSubview(v) }
        addSubview(card)
        NSLayoutConstraint.activate([
            card.widthAnchor.constraint(equalToConstant: Tutorial.wide + 300), card.heightAnchor.constraint(equalToConstant: Tutorial.height), card.centerXAnchor.constraint(equalTo: centerXAnchor),
            title.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 24), title.topAnchor.constraint(equalTo: card.topAnchor, constant: 18),
            count.leadingAnchor.constraint(equalTo: title.trailingAnchor, constant: 12), count.firstBaselineAnchor.constraint(equalTo: title.firstBaselineAnchor),
            text.leadingAnchor.constraint(equalTo: title.leadingAnchor), text.topAnchor.constraint(equalTo: title.bottomAnchor, constant: 8), text.widthAnchor.constraint(equalToConstant: Tutorial.wide),
            next.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -22), next.centerYAnchor.constraint(equalTo: card.centerYAnchor, constant: -10), next.widthAnchor.constraint(equalToConstant: 118), next.heightAnchor.constraint(equalToConstant: 36),
            back.trailingAnchor.constraint(equalTo: next.leadingAnchor, constant: -10), back.centerYAnchor.constraint(equalTo: next.centerYAnchor), back.widthAnchor.constraint(equalToConstant: 88),
            skip.centerXAnchor.constraint(equalTo: next.centerXAnchor), skip.topAnchor.constraint(equalTo: next.bottomAnchor, constant: 12)])
        bottom = card.bottomAnchor.constraint(equalTo: bottomAnchor); bottom.isActive = true; place()
        setAccessibilityElement(true); setAccessibilityRole(.group); setAccessibilityLabel("使用教程")
        show(0)
    }
    required init?(coder: NSCoder) { fatalError() }
    private var bottom: NSLayoutConstraint!

    // MARK: 翻页

    private func show(_ i: Int) {
        index = i
        let p = pages[i], last = i == pages.count - 1
        title.stringValue = p.title; text.stringValue = p.text; count.stringValue = "\(i + 1) / \(pages.count)"
        next.title = last ? "开始使用" : "下一步"; back.isHidden = i == 0; skip.isHidden = last
        p.enter?()
        needsLayout = true; needsDisplay = true
        NSAccessibility.post(element: self, notification: .layoutChanged)
    }
    @objc func forward() { if index + 1 < pages.count { show(index + 1) } else { finish(false) } }
    @objc func backward() { if index > 0 { show(index - 1) } }
    @objc func stop() { finish(true) }
    /// 键盘：回车、空格、→ 下一步，← 上一步，Esc 跳过
    func key(_ e: NSEvent) -> Bool {
        switch e.keyCode {
        case 36, 76, 49, 124: forward()
        case 123: backward()
        case 53: stop()
        default: return false
        }
        return true
    }

    // MARK: 画面

    /// 卡片放在控制条上方。进出全屏、改窗口大小以后再叫一次
    func place() { bottom.constant = -((strip() > 0 ? strip() : 62) + 14); needsDisplay = true }
    override func layout() { super.layout(); needsDisplay = true }
    /// 圈出来的控件在哪里（本视图坐标）
    private var hole: NSRect? {
        guard let v = pages[index].target?(), !v.isHiddenOrHasHiddenAncestor, v.window != nil else { return nil }
        return convert(v.bounds, from: v).insetBy(dx: -5, dy: -4)
    }
    /// 卡片上的按钮照常能点；圈出来、说明可以试的控件也能点；其余地方点了没反应，免得误碰
    override func hitTest(_ p: NSPoint) -> NSView? {
        let q = superview.map { convert(p, from: $0) } ?? p
        if card.frame.contains(q) { return super.hitTest(p) }
        if pages[index].tryIt, let h = hole, h.contains(q) { return nil }
        return self
    }
    override func mouseDown(with e: NSEvent) {}
    override var isOpaque: Bool { false }

    override func draw(_ r: NSRect) {
        let bar = NSRect(x: 0, y: 0, width: bounds.width, height: strip() > 0 ? strip() : 66)
        let dim = NSBezierPath(rect: bar)
        if let h = hole { dim.append(NSBezierPath(roundedRect: h, xRadius: 9, yRadius: 9)) }
        dim.windingRule = .evenOdd
        NSColor(white: 0, alpha: 0.62).setFill(); dim.fill()
        if let h = hole {
            blue.setStroke(); let ring = NSBezierPath(roundedRect: h, xRadius: 9, yRadius: 9); ring.lineWidth = 2.5; ring.stroke()
            // 从卡片指向控件的小箭头
            let x = min(max(h.midX, card.frame.minX + 26), card.frame.maxX - 26), a = NSBezierPath()
            a.move(to: NSPoint(x: x - 9, y: card.frame.minY + 1)); a.line(to: NSPoint(x: x + 9, y: card.frame.minY + 1)); a.line(to: NSPoint(x: x, y: card.frame.minY - 9)); a.close()
            NSColor(srgbRed: 0.11, green: 0.115, blue: 0.13, alpha: 0.97).setFill(); a.fill()
        }
        if pages[index].picture {
            NSColor(white: 0, alpha: 0.72).setFill(); NSRect(x: 0, y: bar.maxY, width: bounds.width, height: bounds.height - bar.maxY).fill(using: .sourceOver)
            setup(NSRect(x: bounds.midX - 380, y: card.frame.maxY + 40, width: 760, height: 330))
        }
    }

    /// 侧面图：Kinect 放多高、人站多远
    private func setup(_ r: NSRect) {
        let plate = NSBezierPath(roundedRect: r, xRadius: 16, yRadius: 16)
        NSColor(srgbRed: 0.07, green: 0.075, blue: 0.09, alpha: 1).setFill(); plate.fill()
        NSColor(white: 1, alpha: 0.14).setStroke(); plate.lineWidth = 1; plate.stroke()
        NSGraphicsContext.saveGraphicsState(); plate.addClip(); defer { NSGraphicsContext.restoreGraphicsState() }
        let ground = r.minY + 62, m: CGFloat = 136, x0 = r.minX + 112                      // 一米画多长、Kinect 在哪里
        func line(_ a: NSPoint, _ b: NSPoint, _ c: NSColor, _ w: CGFloat, dash: Bool = false) {
            let p = NSBezierPath(); p.move(to: a); p.line(to: b); p.lineWidth = w; p.lineCapStyle = .round
            if dash { p.setLineDash([5, 6], count: 2, phase: 0) }
            c.setStroke(); p.stroke()
        }
        func label(_ s: String, _ at: NSPoint, _ c: NSColor = .white, size: CGFloat = 15) {
            let t = NSAttributedString(string: s, attributes: [.font: NSFont.systemFont(ofSize: size, weight: .medium), .foregroundColor: c])
            t.draw(at: NSPoint(x: at.x - t.size().width / 2, y: at.y - t.size().height / 2))
        }
        let grey = NSColor(white: 1, alpha: 0.35), eye = NSPoint(x: x0, y: ground + 1.0 * m)
        // 看得到的范围
        let view = NSBezierPath(); view.move(to: eye); view.line(to: NSPoint(x: r.maxX, y: ground + 2.02 * m)); view.line(to: NSPoint(x: r.maxX, y: ground)); view.line(to: NSPoint(x: x0 + 1.55 * m, y: ground)); view.close()
        blue.withAlphaComponent(0.10).setFill(); view.fill()
        line(NSPoint(x: r.minX + 26, y: ground), NSPoint(x: r.maxX - 26, y: ground), grey, 2)
        // 架子和 Kinect
        line(NSPoint(x: x0, y: ground), NSPoint(x: x0, y: eye.y - 10), grey, 5)
        NSGraphicsContext.saveGraphicsState()
        let turn = NSAffineTransform(); turn.translateX(by: eye.x, yBy: eye.y); turn.rotate(byDegrees: -8); turn.concat()
        NSColor(white: 0.9, alpha: 1).setFill(); NSBezierPath(roundedRect: NSRect(x: -17, y: -10, width: 34, height: 20), xRadius: 5, yRadius: 5).fill()
        NSColor(white: 0.1, alpha: 1).setFill(); NSBezierPath(ovalIn: NSRect(x: 7, y: -6, width: 12, height: 12)).fill()
        NSGraphicsContext.restoreGraphicsState()
        label("Kinect", NSPoint(x: x0, y: eye.y + 28)); label("约 1 米高", NSPoint(x: x0 - 56, y: ground + 0.48 * m), size: 14); label("稍微朝下", NSPoint(x: x0 + 68, y: eye.y + 2), NSColor(white: 1, alpha: 0.75), size: 13)
        // 两位舞者
        for (d, c) in [(CGFloat(2.65), blue), (3.35, orange)] {
            let x = x0 + d * m, hip = ground + 0.92 * m, neck = ground + 1.42 * m
            line(NSPoint(x: x, y: hip), NSPoint(x: x, y: neck), c, 6)
            for s in [CGFloat(-1), 1] {
                line(NSPoint(x: x, y: hip), NSPoint(x: x + s * 14, y: ground + 4), c, 6); line(NSPoint(x: x, y: neck - 6), NSPoint(x: x + s * 26, y: neck - 62), c, 5)
            }
            c.setFill(); NSBezierPath(ovalIn: NSRect(x: x - 14, y: neck + 5, width: 28, height: 28)).fill()
        }
        // 距离
        let y = ground - 22
        line(NSPoint(x: x0 + 2.5 * m, y: y), NSPoint(x: x0 + 3.5 * m, y: y), .white, 2)
        for d in [CGFloat(2.5), 3.5] { line(NSPoint(x: x0 + d * m, y: y - 5), NSPoint(x: x0 + d * m, y: y + 5), .white, 2) }
        line(NSPoint(x: x0, y: y), NSPoint(x: x0 + 2.5 * m, y: y), grey, 2, dash: true)
        label("站在 2.5 到 3.5 米之间", NSPoint(x: x0 + 3 * m, y: y - 18), size: 14)
    }
}
