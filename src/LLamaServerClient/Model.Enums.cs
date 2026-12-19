namespace LLamaServerClient;

/// <summary>
/// Identifies model input and output modalities that can be combined as flags.
/// </summary>
[Flags]
public enum ModelModalities
{
    /// <summary>
    /// No recognized modality is reported.
    /// </summary>
    Unknown = 0,

    /// <summary>
    /// Text input or output.
    /// </summary>
    Text = 1,
    
    /// <summary>
    /// Image input or output.
    /// </summary>
    Image = 2,
    
    /// <summary>
    /// Video input or output.
    /// </summary>
    
    Video = 4,
    /// <summary>
    /// Audio input or output.
    /// </summary>
    
    Audio = 8,
    /// <summary>
    /// The server's decisions modality.
    /// </summary>
    Decisions = 16
}

/// <summary>
/// Identifies chat template features that can be combined as flags.
/// </summary>
[Flags]
public enum ModelCapabilities
{
    /// <summary>
    /// No supported capability is reported.
    /// </summary>
    None = 0,

    /// <summary>
    /// Accepts tool definitions.
    /// </summary>
    Tools = 1,

    /// <summary>
    /// Supports tool call messages.
    /// </summary>
    ToolCalls = 2,

    /// <summary>
    /// Supports multiple tool calls in one message.
    /// </summary>
    ParallelToolCalls = 4,

    /// <summary>
    /// Accepts tool arguments as JSON objects.
    /// </summary>
    ObjectArguments = 8,

    /// <summary>
    /// Supports selecting a reasoning effort.
    /// </summary>
    ReasoningEffort = 16,

    /// <summary>
    /// Supports preserving reasoning in the conversation.
    /// </summary>
    PreserveReasoning = 32,

    /// <summary>
    /// Supports system messages.
    /// </summary>
    SystemRole = 64,

    /// <summary>
    /// Accepts message content as a plain string.
    /// </summary>
    StringContent = 128,

    /// <summary>
    /// Accepts message content as typed parts.
    /// </summary>
    TypedContent = 256
}

/// <summary>
/// Identifies model lifecycle states recognized by the client.
/// </summary>
public enum ModelStatus
{
    /// <summary>
    /// The status is unrecognized or cannot currently be confirmed.
    /// </summary>
    Unknown,

    /// <summary>
    /// The model is loaded; lifecycle transitions require initialized properties.
    /// </summary>
    Loaded,

    /// <summary>
    /// The model is unloaded.
    /// </summary>
    Unloaded,

    /// <summary>
    /// The model is loading or awaiting its property refresh.
    /// </summary>
    Loading,

    /// <summary>
    /// The model is downloading.
    /// </summary>
    Downloading,

    /// <summary>
    /// The model is resident but sleeping; loading completes once its properties are initialized.
    /// </summary>
    Sleeping,

    /// <summary>
    /// The model download is incomplete and the model is stopped.
    /// </summary>
    Incomplete
}

/// <summary>
/// Identifies the vocabulary or tokenizer type reported by llama.cpp.
/// </summary>
public enum ModelVocabType
{
    /// <summary>
    /// A model without a vocabulary.
    /// </summary>
    None = 0,

    /// <summary>
    /// The SentencePiece tokenizer used by LLaMA models.
    /// </summary>
    Spm = 1,

    /// <summary>
    /// A byte-level BPE tokenizer, such as GPT-2's.
    /// </summary>
    Bpe = 2,

    /// <summary>
    /// A WordPiece tokenizer, such as BERT's.
    /// </summary>
    Wpm = 3,

    /// <summary>
    /// A unigram tokenizer, such as T5's.
    /// </summary>
    Ugm = 4,

    /// <summary>
    /// The greedy tokenizer used by RWKV models.
    /// </summary>
    Rwkv = 5,

    /// <summary>
    /// The PLaMo-2 tokenizer.
    /// </summary>
    Plamo2 = 6,

    /// <summary>
    /// A dummy tokenizer used for testing.
    /// </summary>
    Test = 7,

    /// <summary>
    /// The PLaMo-3 tokenizer.
    /// </summary>
    Plamo3 = 8,
}
