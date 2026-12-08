export function scrollToHighlight(container, selection) {
    if (!container || container.dataset.ocrSelection !== String(selection)) return;

    const line = container.querySelector(".line.hl");
    if (!line) return;

    const offset = line.getBoundingClientRect().top - container.getBoundingClientRect().top;
    const topPadding = Number.parseFloat(getComputedStyle(container).paddingTop) || 0;
    container.scrollTop += offset - container.clientTop - topPadding;
}
