# OpenAI audio specification

## Scope

The [audio client](../../src/Incursa.OpenAI.Agents/OpenAI/IOpenAiAudioClient.cs) supports file transcription and speech generation. A transcription request reads a file from a stream and returns one completed result. Realtime voice and streamed transcription events are outside this contract.

## Requirements

- **LIB-OAI-AUDIO-001** covers the [shipped audio API](../../src/Incursa.OpenAI.Agents/PublicAPI.Shipped.txt), including the client, requests, responses and validation options.
- **LIB-OAI-AUDIO-002** requires transcription to forward the model, file name, prompt, language, timestamp choices and log probability setting. The result preserves text, language, duration, word and segment timing, and the raw transcription.
- **LIB-OAI-AUDIO-003** requires speech generation to forward the model, input, voice, format, instructions and speed. The result includes audio bytes, format and media type. The default format is MP3.
- **LIB-OAI-AUDIO-004** requires local validation before creating an SDK client. Empty inputs, disallowed extensions, mismatched headers when sniffing is enabled and seekable inputs over the configured size limit are rejected. For non-seekable inputs, the client replays the bytes read during validation.
- **LIB-OAI-AUDIO-005** requires both [audio operations](../../src/Incursa.OpenAI.Agents/OpenAI/OpenAiAudioClient.cs) to translate SDK service failures into an invalid operation exception. Its message names the operation and includes the SDK message and any available raw response body. Its inner exception is the original SDK failure.
- **LIB-OAI-AUDIO-006** requires both operations to forward the caller's cancellation token to the SDK and propagate cancellation as a canceled task.

The [extensions specification](extensions-integration-spec.md) covers audio client registration.
