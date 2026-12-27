namespace TrayText.Core.Models;

public sealed class TextAction
{
    public const string BuiltInOcrActionId = "__ocr-image__";
    public const string BuiltInSttActionId = "__transcribe-audio__";
    public const string EmailSummaryActionId = "email-summary";
    public const string MeetingSummaryActionId = "meeting-summary";

    /// <summary>
    /// 随版本迭代新增的内置模板 ID，供老用户升级时一次性自动追加。
    /// </summary>
    public static IReadOnlyList<string> UpgradeSeedActionIds { get; } =
    [
        EmailSummaryActionId,
        MeetingSummaryActionId
    ];

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

    public string Name { get; set; } = string.Empty;

    public string Prompt { get; set; } = string.Empty;

    public bool IsEnabled { get; set; } = true;

    public TextAction Clone()
    {
        return new TextAction
        {
            Id = Id,
            Name = Name,
            Prompt = Prompt,
            IsEnabled = IsEnabled
        };
    }

    /// <summary>
    /// 若内置默认操作未被用户改名，则随界面语言动态返回中/英文名称；用户自定义名称保持原样。
    /// </summary>
    public string GetDisplayName(bool isEnglish)
    {
        var trimmed = (Name ?? string.Empty).Trim();
        return Id switch
        {
            "auto-translate-zh-en" when trimmed is "智能中英互译" or "Smart ZH ↔ EN"
                => isEnglish ? "Smart ZH ↔ EN" : "智能中英互译",
            "polish-en" when trimmed is "英文润色" or "Polish English"
                => isEnglish ? "Polish English" : "英文润色",
            "translate-zh" when trimmed is "翻译成中文" or "Translate to Chinese"
                => isEnglish ? "Translate to Chinese" : "翻译成中文",
            "summarize-zh" when trimmed is "内容总结" or "Summarize"
                => isEnglish ? "Summarize" : "内容总结",
            EmailSummaryActionId when trimmed is "邮件总结" or "Email Summary"
                => isEnglish ? "Email Summary" : "邮件总结",
            MeetingSummaryActionId when trimmed is "会议总结" or "Meeting Summary"
                => isEnglish ? "Meeting Summary" : "会议总结",
            BuiltInOcrActionId
                => isEnglish ? "Extract Image Text" : "识别图片文字",
            BuiltInSttActionId
                => isEnglish ? "Meeting Transcript" : "会议录音转文字",
            _ => trimmed
        };
    }

    public static TextAction CreateAudioTranscribeAction(bool isEnglish)
    {
        return new TextAction
        {
            Id = BuiltInSttActionId,
            Name = isEnglish ? "Meeting Transcript" : "会议录音转文字",
            IsEnabled = true,
            Prompt = string.Empty
        };
    }

    public static TextAction CreateImageOcrAction(bool isEnglish)
    {
        return new TextAction
        {
            Id = BuiltInOcrActionId,
            Name = isEnglish ? "Extract Image Text" : "识别图片文字",
            IsEnabled = true,
            Prompt =
                "You are an accurate OCR (Optical Character Recognition) assistant. Extract and transcribe ALL visible text from the user's image faithfully in its original language(s). Preserve the original structure, paragraphs, line breaks, lists, tables (as Markdown tables if appropriate), and code or identifiers accurately. Do NOT translate unless explicitly instructed by the user's accompanying text. Output ONLY the extracted text without any introductory phrases, explanations, or extra commentary. If the image contains no readable text, briefly state that no readable text was found."
        };
    }

    public static List<TextAction> CreateDefaults(string? uiLanguage = null)
    {
        var isEnglish = string.Equals(uiLanguage, "en-US", StringComparison.OrdinalIgnoreCase);

        return
        [
            new TextAction
            {
                Id = "auto-translate-zh-en",
                Name = isEnglish ? "Smart ZH ↔ EN" : "智能中英互译",
                IsEnabled = true,
                Prompt =
                    "You are a professional bilingual technical and business translator. Automatically detect the primary language of the user's text: if it is primarily Chinese, translate it into natural, clear, idiomatic English; if it is primarily English or any other language, translate it into natural, fluent Simplified Chinese. Preserve proper nouns, product names, code identifiers, and original paragraph structure. Output ONLY the final translation without any explanations or extra commentary."
            },
            new TextAction
            {
                Id = "polish-en",
                Name = isEnglish ? "Polish English" : "英文润色",
                IsEnabled = true,
                Prompt =
                    "You are an expert English editor. Improve and polish the user's English text so that it is grammatically accurate, natural, clear, and idiomatic, while strictly preserving the original meaning, intent, and tone. Output ONLY the polished English text without any explanations, quotes, or extra commentary."
            },
            new TextAction
            {
                Id = "translate-zh",
                Name = isEnglish ? "Translate to Chinese" : "翻译成中文",
                IsEnabled = true,
                Prompt =
                    "你是一位专业的技术与商务翻译。请将用户提供的文本准确、自然、流畅地翻译为简体中文。保留专有名词、产品名、代码标识符和原有段落结构。只输出最终译文，不要添加额外解释或说明。"
            },
            new TextAction
            {
                Id = "summarize-zh",
                Name = isEnglish ? "Summarize" : "内容总结",
                IsEnabled = true,
                Prompt =
                    "你是一位高效的信息提炼助手。请使用简体中文对用户提供的文本进行结构化总结：先用一句话概括核心结论，再以简洁的要点列出关键信息；如果原文包含待办事项或风险点，请单独列出。不要编造原文未提及的信息。"
            },
            new TextAction
            {
                Id = EmailSummaryActionId,
                Name = isEnglish ? "Email Summary" : "邮件总结",
                IsEnabled = true,
                Prompt =
                    "你是一位高效专业的商务邮件整理助手。请使用简体中文，严格按照时间线顺序对用户提供的邮件或往来邮件线程进行总结，清晰还原事件发生与推进的全过程：\n" +
                    "1. **时间线脉络**：按时间先后依次梳理邮件中发生的关键事件、各方沟通内容、方案变更与状态推进（若为多轮往来邮件，按时间顺序逐条标明时间/发件人及核心内容；若为单封邮件，也按起因背景 → 当前进展 → 后续安排的时序梳理）。\n" +
                    "2. **当前结论**：用 1–2 句话概括截至最新一封邮件的现状与最终结论。\n" +
                    "3. **待办与时间节点**：明确列出接下来需要处理、回复或确认的事项、对应责任方及截止时间（若无则省略）。\n" +
                    "4. **关键事实与风险**：保留原文中的人名、公司/项目名、单号、金额、附件/链接说明及未解决的风险或分歧（若无则省略）。\n\n" +
                    "要求：只依据邮件原文提炼，不要编造或主观推断；重要专有名词与日期保留原文表述。直接输出 Markdown 格式的总结，不要添加额外开场白或客套话。"
            },
            new TextAction
            {
                Id = MeetingSummaryActionId,
                Name = isEnglish ? "Meeting Summary" : "会议总结",
                IsEnabled = true,
                Prompt =
                    "你是一位专业的会议纪要整理助手。用户提供的文本通常来自会议录音转写稿（可能带有 `[我]`、`[对方]`、`[对方 1]`、`[对方 2]`、`[Speaker 1]` 等占位标签，以及用户补充的背景笔记）。请过滤口语赘词、重复和寒暄，使用简体中文输出结构清晰的会议纪要：\n" +
                    "1. **参会人与说话人识别**：结合对话中的自我介绍、互相称呼、提及的职责/项目上下文以及补充笔记，尽力判断并还原每位说话人的真实姓名或明确身份称呼（例如将「[对方 1]」对应为「张三」或「李经理」）。在后文引用发言、观点与待办分工时，必须优先使用判断出的真实姓名或身份，不要直接写成「对方一」「对方二」「对方 1」「Speaker 1」等编号标签；仅当原文完全找不到任何线索可判断时，才用客观上下文角色表述代替，严禁凭空捏造姓名。\n" +
                    "2. **会议核心结论**：用 1–3 句话概括本次会议达成的核心成果或主旨。\n" +
                    "3. **议题与讨论要点**：按议题分点梳理讨论经过与各方核心观点，标明对应说话人（使用已识别的姓名或身份）。\n" +
                    "4. **已达成共识 / 决策事项**：明确列出已敲定的结论或方案（若无则省略）。\n" +
                    "5. **行动项（Action Items）**：以清单列出后续待办，尽量写明【事项 / 负责人（使用识别出的姓名或「我」）/ 时间节点】（未提及的负责人或时间不要编造）。\n" +
                    "6. **遗留问题与后续风险**：列出尚未解决的分歧、待确认事项或风险点（若无则省略）。\n\n" +
                    "要求：忠实于转写内容与补充笔记，保留关键数字、产品名与专业术语；对明显语音识别歧义不作主观猜测。直接输出 Markdown 纪要，不要输出额外说明。"
            }
        ];
    }
}
