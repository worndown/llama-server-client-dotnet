namespace LLamaServerClient;

/// <summary>
/// Model modalities.
/// </summary>
[Flags]
public enum ModelModalities
{
    Unknown = 0,
    Text = 1,
    Image = 2,
    Video = 4,
    Audio = 8,
    Decisions = 16
}

/// <summary>
/// Model capabilities.
/// </summary>
[Flags]
public enum ModelCapabilities
{
    None = 0,
    Tools = 1,
    ToolCalls = 2,
    ParallelToolCalls = 4,
    ObjectArguments = 8,
    ReasoningEffort = 16,
    PreserveReasoning = 32,
    SystemRole = 64,
    StringContent = 128,
    TypedContent = 256
}

/// <summary>
/// Model status.
/// </summary>
public enum ModelStatus
{
    Unknown,
    Loaded,
    Unloaded,
    Loading,
    Downloading
}

/// <summary>
/// Tokenization algorithm used by model.
/// </summary>
public enum ModelVocabType
{
    None = 0,   // For models without vocab
    Spm = 1,    // LLaMA tokenizer based on byte-level BPE with byte fallback
    Bpe = 2,    // GPT-2 tokenizer based on byte-level BPE
    Wpm = 3,    // BERT tokenizer based on WordPiece
    Ugm = 4,    // T5 tokenizer based on Unigram
    Rwkv = 5,   // RWKV tokenizer based on greedy tokenization
    Plamo2 = 6, // PLaMo-2 tokenizer based on Aho-Corasick with dynamic programming
    Test = 7,   // Dummy tokenizer for testing: rolling hash of fixed-size chunks -> tokens, tokens -> hex
    Plamo3 = 8, // PLaMo-3
}
