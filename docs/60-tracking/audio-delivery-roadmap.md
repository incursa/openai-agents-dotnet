# Audio delivery roadmap

The audio release covers file transcription and text-to-speech. Realtime voice and tracing have separate design tracks.

## Release sequence

1. Define the [release scope and success criteria](../10-product/audio-apis-v1-roadmap.md).
2. Document the [architecture](../20-architecture/audio-apis-v1.md) and the decisions to [expose a standalone audio API](../40-decisions/adr-standalone-audio-api-surface.md) and [keep realtime voice separate](../40-decisions/adr-realtime-voice-separate-subsystem.md).
3. Define the [core audio contracts](../../specs/libraries/openai-audio-spec.md) and implement the client adapter.
4. Implement file transcription with optional word and segment timestamps.
5. Implement text-to-speech with binary audio output.
6. Add [dependency injection options and host integration](../../specs/libraries/extensions-integration-spec.md#requirements).
7. Verify behavior with tests, update public API baselines, and prepare the release.
8. Update [samples](../../samples/), documentation, and the [parity scope](../parity/manifest.md).

## Follow-on designs

- [Realtime voice subsystem](../20-architecture/realtime-voice-subsystem.md)
- [Tracing and exporters](../20-architecture/tracing-and-exporters.md)
