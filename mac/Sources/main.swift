import AppKit

ensureDir(supportDir) // before anything else writes there
let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.setActivationPolicy(.accessory)
app.run()
