using System.ComponentModel.DataAnnotations;

namespace AIToolbox.Web.Models;

public enum ExternalResourceType
{
    [Display(Name = "Azure Speech-to-Text")]
    AzureSpeech = 0,

    /// <summary>
    /// The Call Data API/Caller Tray boundary (owned by a separate team). ConfigJson carries
    /// {"baseUrl":"https://..."}; SecretCipherText carries the shared X-API-Key credential they
    /// issue us for calling their entity-detected endpoint. See
    /// AIToolbox/TODO_Lists/call-data-api-contract.md.
    /// </summary>
    [Display(Name = "Call Data API")]
    CallDataApi = 1,

    /// <summary>
    /// Azure AI Document Intelligence, used by Document Q&amp;A to read PDFs (layout model: text, tables, OCR).
    /// ConfigJson: {"endpoint":"https://..."}; SecretCipherText: the resource key.
    /// </summary>
    [Display(Name = "Azure Document Intelligence")]
    AzureDocumentIntelligence = 2,

    /// <summary>
    /// An Azure OpenAI embedding deployment, used by Document Q&amp;A to index passages and questions.
    /// ConfigJson: {"endpoint":"https://...","deployment":"text-embedding-3-large","dimensions":3072}; SecretCipherText: the key.
    /// </summary>
    [Display(Name = "Azure OpenAI embeddings")]
    AzureOpenAiEmbeddings = 3,

    /// <summary>
    /// Azure AI Search, holding Document Q&amp;A's passage index.
    /// ConfigJson: {"endpoint":"https://....search.windows.net","indexName":"docs-chunks"}; SecretCipherText: an admin key.
    /// </summary>
    [Display(Name = "Azure AI Search")]
    AzureAiSearch = 4,

    /// <summary>
    /// The Entra app Document Q&amp;A uses to read SharePoint through Microsoft Graph (application permission Sites.Selected,
    /// granted read on each knowledge base's site). It signs in with a certificate from the server's certificate store, so
    /// there is no stored secret. ConfigJson: {"tenantId":"...","clientId":"...","certificateThumbprint":"..."}.
    /// </summary>
    [Display(Name = "SharePoint (Microsoft Graph app)")]
    SharePointGraph = 5
}
