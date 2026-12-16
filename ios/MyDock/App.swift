// MyDock on the iPhone: one full-screen page from the computer, reached over the Wi-Fi (HTTPS, certificate pinned).
import UIKit

@main
final class AppDelegate: UIResponder, UIApplicationDelegate {}  // the one scene is set up in Info.plist

final class SceneDelegate: UIResponder, UIWindowSceneDelegate {
    var window: UIWindow?
    private var panel: PanelController?

    func scene(_ scene: UIScene, willConnectTo session: UISceneSession, options: UIScene.ConnectionOptions) {
        guard let ws = scene as? UIWindowScene else { return }
        let w = UIWindow(windowScene: ws)
        w.backgroundColor = .black
        w.tintColor = Look.accent      // the system's questions and links too
        let p = PanelController()
        w.rootViewController = p
        w.makeKeyAndVisible()
        window = w
        panel = p
        if let u = options.urlContexts.first?.url { p.open(url: u) }   // opened from a mydock:// link
    }

    func scene(_ scene: UIScene, openURLContexts contexts: Set<UIOpenURLContext>) {
        if let u = contexts.first?.url { panel?.open(url: u) }
    }

    // nothing runs while the app is not on screen
    func sceneDidBecomeActive(_ scene: UIScene) { panel?.setActive(true) }
    func sceneWillResignActive(_ scene: UIScene) { panel?.setActive(false) }
}
