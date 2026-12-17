namespace SentinelKnowledgebase.Application.Services.Interfaces;

public interface IMonitoringService
{
    void IncrementProcessedCaptures();
    void RecordCaptureProcessingDuration(double durationMilliseconds, string status);
    void RecordAiTokenUsage(int inputTokens, int outputTokens, int totalTokens, string operation);
    void RecordEmbeddingGenerationLatency(double durationMilliseconds);
    void RecordClusteringUpdate(long comparisons, bool fullBuild, string outcome, double durationMilliseconds, double lagMilliseconds);
    void RecordClusterMetadata(string outcome);
}
