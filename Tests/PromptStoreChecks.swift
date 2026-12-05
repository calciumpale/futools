import Carbon
import Foundation

@main
@MainActor
enum PromptStoreChecks {
    static func main() {
        do {
            try searchMatchesTermsAcrossFieldsInLibraryOrder()
            try editsMultilineTextAndEmptyLibraryPersistWithShortcut()
            try storesIndependentShortcutsAndRejectsDuplicates()
            try migratesLegacyShortcutsWithoutChangingTheCommandChord()
            try movingPromptsUpdatesStoredAndFilteredOrder()
            try failedSaveDoesNotReplaceCurrentLibrary()
            try unreadableLibraryIsPreservedWhenSaveIsAttempted()
            print("Passed 7 prompt library checks.")
        } catch {
            FileHandle.standardError.write(Data("Prompt library check failed: \(error.localizedDescription)\n".utf8))
            exit(EXIT_FAILURE)
        }
    }

    private static func searchMatchesTermsAcrossFieldsInLibraryOrder() throws {
        let file = temporaryLibrary()
        defer { try? FileManager.default.removeItem(at: file.deletingLastPathComponent()) }
        let store = PromptStore(fileURL: file)
        let first = Prompt(title: "Café 笔记", body: "Beta 版复盘", category: "工作", symbol: "doc.text")
        let second = Prompt(title: "复盘清单", body: "Café notes", category: "Beta", symbol: "list.bullet")
        let partialMatch = Prompt(title: "Café", body: "只有一个关键词", category: "工作", symbol: "doc.text")
        for prompt in [first, second, partialMatch] {
            try expect(store.upsert(prompt), "Could not save search fixture \(prompt.title).")
        }

        try expect(store.matching("  cafe\nＢＥＴＡ  ").map(\.id) == [first.id, second.id],
                   "Search did not match all normalized terms in library order.")
        try expect(store.movePrompt(second.id, relativeTo: first.id, after: false), "Could not reorder search fixtures.")
        try expect(store.matching("cafe beta").map(\.id) == [second.id, first.id], "Search kept the cached order after a move.")
        var edited = second
        edited.category = "计划"
        try expect(store.upsert(edited), "Could not edit the indexed prompt.")
        try expect(store.matching("cafe beta").map(\.id) == [first.id], "Search matched text removed by an edit.")
        try expect(store.remove(first.id), "Could not delete the indexed prompt.")
        try expect(store.matching("cafe beta").isEmpty, "Search kept a deleted prompt in its cache.")
        let composed = Prompt(title: "组合字符", body: "👩‍💻 · 🇸🇬 · कि")
        try expect(store.upsert(composed), "Could not save the compound-character fixture.")
        try expect(store.matching("👩‍💻").map(\.id) == [composed.id], "Search lost a whole compound character.")
        for fragment in ["💻", "🇬", "क"] {
            try expect(!store.matching(fragment).contains(where: { $0.id == composed.id }),
                       "Search matched a fragment of a compound character.")
        }
        try expect(store.matching(" \n\t") == store.prompts, "A blank search did not show the library.")
    }

    private static func editsMultilineTextAndEmptyLibraryPersistWithShortcut() throws {
        let file = temporaryLibrary()
        defer { try? FileManager.default.removeItem(at: file.deletingLastPathComponent()) }
        let store = PromptStore(fileURL: file)
        for prompt in store.prompts {
            try expect(store.remove(prompt.id), "Could not remove a starter prompt.")
        }
        var prompt = Prompt(title: "占位标题", body: "先保存", category: "开发", symbol: "terminal")
        let shortcut = HotKey(keyCode: UInt32(kVK_ANSI_P), modifiers: UInt32(cmdKey | controlKey), keyLabel: "P")
        try expect(store.upsert(prompt), "Could not create a prompt.")
        try expect(store.setShortcut(shortcut), "Could not save a shortcut.")

        prompt.title = "检查代码"
        prompt.body = "请检查以下代码。\n\n    return result\n"
        try expect(store.upsert(prompt), "Could not edit an existing prompt.")
        let reopened = PromptStore(fileURL: file)
        try expect(reopened.prompts == [prompt], "Reloading did not preserve the exact multiline prompt.")
        try expect(reopened.shortcut == shortcut && reopened.shortcut.display == shortcut.display,
                   "Reloading did not preserve the custom shortcut.")

        try expect(reopened.remove(prompt.id), "Could not remove the last prompt.")
        let empty = PromptStore(fileURL: file)
        try expect(empty.prompts.isEmpty, "Reloading an empty library restored the starters.")
        try expect(empty.shortcut == shortcut, "Removing the last prompt reset the custom shortcut.")
    }

    private static func failedSaveDoesNotReplaceCurrentLibrary() throws {
        let file = temporaryLibrary()
        let folder = file.deletingLastPathComponent()
        defer { try? FileManager.default.removeItem(at: folder) }
        let store = PromptStore(fileURL: file)
        let original = store.prompts
        try Data("目录位置被普通文件占用".utf8).write(to: folder)

        let prompt = Prompt(title: "新增", body: "提示词", category: "工作", symbol: "doc.text")
        try expect(!store.upsert(prompt), "Saving into an invalid destination succeeded.")
        try expect(store.prompts == original, "A failed save changed the in-memory library.")
        try expect(store.storageError != nil, "A failed save did not publish an error.")
    }

    private static func storesIndependentShortcutsAndRejectsDuplicates() throws {
        let file = temporaryLibrary()
        defer { try? FileManager.default.removeItem(at: file.deletingLastPathComponent()) }
        let store = PromptStore(fileURL: file)
        try expect(store.shortcut == .defaultValue && store.compactShortcut == .compactDefaultValue &&
                   store.copilotShortcut == .copilotDefaultValue && store.screenshotHotKey == .screenshotDefault &&
                   store.selectionHotKey == .selectionDefault,
                   "A new store did not use independent shortcut defaults.")
        try expect(HotKey.screenshotDefault.display == "⌃⌥S", "Screenshot did not use the expected default chord.")
        try expect(HotKey.selectionDefault.display == "⌃⌥T", "Selection lookup did not use the expected default chord.")

        let compact = HotKey(keyCode: UInt32(kVK_ANSI_P), modifiers: UInt32(cmdKey | controlKey), keyLabel: "P")
        let command = HotKey(keyCode: UInt32(kVK_ANSI_F), modifiers: UInt32(cmdKey | optionKey), keyLabel: "F")
        let copilot = HotKey(keyCode: UInt32(kVK_ANSI_K), modifiers: UInt32(cmdKey | controlKey), keyLabel: "K")
        let screenshot = HotKey(keyCode: UInt32(kVK_ANSI_S), modifiers: UInt32(cmdKey | controlKey), keyLabel: "S")
        let selection = HotKey(keyCode: UInt32(kVK_ANSI_T), modifiers: UInt32(cmdKey | controlKey), keyLabel: "T")
        try expect(store.setCompactShortcut(compact), "Could not save compact shortcut.")
        try expect(store.setShortcut(command), "Could not change command shortcut independently.")
        try expect(store.setCopilotShortcut(copilot), "Could not save a third independent binding.")
        try expect(store.setScreenshotHotKey(screenshot), "Could not save the screenshot binding independently.")
        try expect(store.setSelectionHotKey(selection), "Could not save the selection lookup binding independently.")
        try expect(store.upsert(Prompt(title: "新增", body: "正文")), "Saving a prompt lost an independent binding.")
        let beforeConflict = try Data(contentsOf: file)
        let bindings: [(HotKey, (HotKey) -> Bool)] = [
            (command, store.setShortcut), (compact, store.setCompactShortcut),
            (copilot, store.setCopilotShortcut), (screenshot, store.setScreenshotHotKey), (selection, store.setSelectionHotKey)
        ]
        for (current, update) in bindings {
            for (other, _) in bindings where other != current {
                try expect(!update(other), "Store accepted a duplicate shortcut.")
            }
        }
        try expect(try Data(contentsOf: file) == beforeConflict, "Rejecting a shortcut collision modified the library.")

        let reopened = PromptStore(fileURL: file)
        try expect(reopened.shortcut == command && reopened.compactShortcut == compact && reopened.copilotShortcut == copilot &&
                   reopened.screenshotHotKey == screenshot && reopened.selectionHotKey == selection,
                   "A persisted binding was lost or overwritten.")
        try expect(reopened.setScreenshotHotKey(.screenshotDefault), "Could not restore the screenshot default.")
        try expect(reopened.setSelectionHotKey(.selectionDefault), "Could not restore the selection lookup default.")
        let reset = PromptStore(fileURL: file)
        try expect(reset.screenshotHotKey == .screenshotDefault && reset.selectionHotKey == .selectionDefault,
                   "A restored default was not saved.")
    }

    private static func migratesLegacyShortcutsWithoutChangingTheCommandChord() throws {
        struct LegacyLibrary: Encodable {
            let prompts: [Prompt]
            let shortcut: HotKey
            var compactShortcut: HotKey? = nil
            var copilotShortcut: HotKey? = nil
            var screenshotHotKey: HotKey? = nil
        }

        let file = temporaryLibrary()
        let folder = file.deletingLastPathComponent()
        defer { try? FileManager.default.removeItem(at: folder) }
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let prompt = Prompt(title: "旧提示词", body: "旧正文")
        for command in [HotKey.defaultValue, .compactDefaultValue, .copilotDefaultValue, .screenshotDefault, .selectionDefault] {
            let original = try JSONEncoder().encode(LegacyLibrary(prompts: [prompt], shortcut: command))
            try original.write(to: file)
            let store = PromptStore(fileURL: file)
            try expect(store.shortcut == command && store.prompts == [prompt], "Migration changed the existing library.")
            try expect(store.compactShortcut != command, "Migration assigned a chord already used by the command panel.")
            try expect(store.copilotShortcut != command && store.copilotShortcut != store.compactShortcut,
                       "Migration reused a binding for Copilot.")
            try expect((store.screenshotHotKey == .screenshotDefault) == (command != .screenshotDefault),
                       "Migration did not prefer the free screenshot default.")
            try expect((store.selectionHotKey == .selectionDefault) == (command != .selectionDefault),
                       "Migration did not prefer the free selection lookup default.")
            if command != .compactDefaultValue {
                try expect(store.compactShortcut == .compactDefaultValue, "Migration missed the normal compact default.")
            }
            try expect(try Data(contentsOf: file) == original, "Opening a legacy library rewrote its contents.")
            try expect(store.upsert(prompt), "Could not save a migrated library.")
            let reopened = PromptStore(fileURL: file)
            try expect(reopened.compactShortcut == store.compactShortcut && reopened.copilotShortcut == store.copilotShortcut &&
                       reopened.screenshotHotKey == store.screenshotHotKey && reopened.selectionHotKey == store.selectionHotKey,
                       "The migrated bindings did not persist.")
        }

        let legacyCommand = HotKey.screenshotDefault
        let legacyCompact = HotKey(keyCode: UInt32(kVK_ANSI_S), modifiers: UInt32(controlKey | optionKey | shiftKey), keyLabel: "S")
        let legacyCopilot = HotKey(keyCode: UInt32(kVK_ANSI_S), modifiers: UInt32(controlKey | optionKey | cmdKey), keyLabel: "S")
        let legacy = LegacyLibrary(prompts: [prompt], shortcut: legacyCommand, compactShortcut: legacyCompact, copilotShortcut: legacyCopilot)
        let original = try JSONEncoder().encode(legacy)
        try original.write(to: file)
        let store = PromptStore(fileURL: file)
        try expect(store.shortcut == legacyCommand && store.compactShortcut == legacyCompact && store.copilotShortcut == legacyCopilot,
                   "A screenshot migration overwrote an existing binding.")
        try expect(![legacyCommand, legacyCompact, legacyCopilot].contains(store.screenshotHotKey),
                   "Migration did not find a free screenshot binding when the first choices were occupied.")
        try expect(try Data(contentsOf: file) == original, "Opening a three-binding library rewrote its contents.")

        let previousVersion = LegacyLibrary(
            prompts: [prompt], shortcut: .selectionDefault,
            compactShortcut: HotKey(keyCode: UInt32(kVK_ANSI_T), modifiers: UInt32(controlKey | optionKey | shiftKey), keyLabel: "T"),
            copilotShortcut: HotKey(keyCode: UInt32(kVK_ANSI_T), modifiers: UInt32(controlKey | optionKey | cmdKey), keyLabel: "T"),
            screenshotHotKey: HotKey(keyCode: UInt32(kVK_ANSI_T), modifiers: UInt32(controlKey | optionKey | shiftKey | cmdKey), keyLabel: "T")
        )
        let previousData = try JSONEncoder().encode(previousVersion)
        try previousData.write(to: file)
        let migrated = PromptStore(fileURL: file)
        let priorBindings = [previousVersion.shortcut, previousVersion.compactShortcut,
                             previousVersion.copilotShortcut, previousVersion.screenshotHotKey].compactMap { $0 }
        try expect([migrated.shortcut, migrated.compactShortcut, migrated.copilotShortcut, migrated.screenshotHotKey] == priorBindings,
                   "Selection lookup migration overwrote an existing shortcut.")
        try expect(!priorBindings.contains(migrated.selectionHotKey), "Selection lookup migration reused an occupied chord.")
        try expect(!migrated.setSelectionHotKey(.selectionDefault), "Reset accepted an occupied selection lookup default.")
        try expect(try Data(contentsOf: file) == previousData, "Opening a four-binding library or rejecting a collision rewrote it.")
        try expect(migrated.upsert(prompt), "Could not save migrated selection lookup settings.")
        try expect(PromptStore(fileURL: file).selectionHotKey == migrated.selectionHotKey, "The migrated selection binding was lost.")
    }

    private static func movingPromptsUpdatesStoredAndFilteredOrder() throws {
        let file = temporaryLibrary()
        defer { try? FileManager.default.removeItem(at: file.deletingLastPathComponent()) }
        let store = PromptStore(fileURL: file)
        let starters = store.prompts
        try expect(starters.count >= 2, "The starter library needs two entries for the no-op move check.")
        let missing = UUID()
        try expect(!store.movePrompt(missing, relativeTo: starters[0].id, after: true), "A missing source was accepted.")
        try expect(!store.movePrompt(starters[0].id, relativeTo: missing, after: false), "A missing target was accepted.")
        try expect(!store.movePrompt(starters[0].id, relativeTo: starters[0].id, after: false), "A self-drop was accepted.")
        try expect(store.movePrompt(starters[0].id, relativeTo: starters[1].id, after: false),
                   "An adjacent drop in the same position should succeed as a no-op.")
        try expect(store.movePrompt(starters[1].id, relativeTo: starters[0].id, after: true),
                   "An adjacent drop in the opposite direction should succeed as a no-op.")
        try expect(store.prompts == starters && !FileManager.default.fileExists(atPath: file.path),
                   "An invalid or no-op move wrote or changed the library.")

        let first = Prompt(title: "第一项", body: "待排序", category: "排序检查")
        let second = Prompt(title: "第二项", body: "待排序")
        let third = Prompt(title: "第三项", body: "待排序", category: "排序检查")
        for prompt in [first, second, third] {
            try expect(store.upsert(prompt), "Could not save reorder fixture \(prompt.title).")
        }

        try expect(store.movePrompt(first.id, relativeTo: third.id, after: true), "Could not move a prompt down.")
        try expect(store.prompts == starters + [second, third, first], "Moving down placed the prompt incorrectly.")
        try expect(store.movePrompt(third.id, relativeTo: second.id, after: false), "Could not move a prompt up.")
        try expect(store.prompts == starters + [third, second, first], "Moving up placed the prompt incorrectly.")

        let reopened = PromptStore(fileURL: file)
        try expect(reopened.prompts == store.prompts, "Reloading lost the changed prompt order.")
        try expect(reopened.matching("排序检查") == [third, first], "Filtering lost the changed prompt order.")
    }

    private static func unreadableLibraryIsPreservedWhenSaveIsAttempted() throws {
        let file = temporaryLibrary()
        let folder = file.deletingLastPathComponent()
        defer { try? FileManager.default.removeItem(at: folder) }
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let original = Data("This existing file is not valid JSON.".utf8)
        try original.write(to: file)

        let store = PromptStore(fileURL: file)
        let prompt = Prompt(title: "新增", body: "提示词", category: "工作", symbol: "doc.text")
        try expect(store.storageError != nil, "An unreadable library did not publish an error.")
        try expect(!store.upsert(prompt), "An unreadable library accepted a write.")
        try expect(try Data(contentsOf: file) == original, "An unreadable library was overwritten.")
    }

    private static func temporaryLibrary() -> URL {
        FileManager.default.temporaryDirectory
            .appendingPathComponent("PromptDockTests-\(UUID().uuidString)", isDirectory: true)
            .appendingPathComponent("library.json")
    }

    private static func expect(_ condition: @autoclosure () throws -> Bool, _ message: String) throws {
        guard try condition() else { throw CheckFailure(errorDescription: message) }
    }

    private struct CheckFailure: LocalizedError {
        let errorDescription: String?
    }
}
