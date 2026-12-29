import SwiftUI

@main
struct FilerApp: App {
    @State private var model = AppModel()
    @Environment(\.scenePhase) private var phase

    var body: some Scene {
        WindowGroup {
            HomeView()
                .environment(model)
                .onOpenURL { model.open($0) }
                .onChange(of: phase, initial: true) { _, phase in
                    if phase == .active { model.activate() }
                }
        }
    }
}
