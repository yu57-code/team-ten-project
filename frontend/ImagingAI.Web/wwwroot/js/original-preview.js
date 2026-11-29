export async function createPreviewUrl(stream, mimeType, expectedLength) {
    const content = await stream.arrayBuffer();
    if (content.byteLength === 0 || (expectedLength !== null && content.byteLength !== expectedLength)) {
        throw new Error("Original preview stream was empty or incomplete.");
    }

    return URL.createObjectURL(new Blob([content], { type: mimeType }));
}
