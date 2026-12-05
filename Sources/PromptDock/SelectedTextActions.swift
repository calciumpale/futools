import Foundation

enum SelectionTranslationLanguage: String, CaseIterable, Identifiable, Sendable {
    case automatic, simplifiedChinese, english, japanese, korean

    var id: String { rawValue }

    var title: String {
        switch self {
        case .automatic: return "自动"
        case .simplifiedChinese: return "简体中文"
        case .english: return "英语"
        case .japanese: return "日语"
        case .korean: return "韩语"
        }
    }

    var instruction: String {
        if self == .automatic {
            return "如果原文主要是中文，译成英语。其他语言译成简体中文。"
        }
        return "将原文译成\(title)。"
    }
}

struct SelectionSearchResult: Sendable {
    let answer: String
    // Order matches the numbered citations in the answer.
    let sources: [CopilotSource]
}
