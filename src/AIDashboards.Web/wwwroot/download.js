// Hands a file made by the app to the browser.
window.saveFile = async (name, stream) => {
    const url = URL.createObjectURL(new Blob([await stream.arrayBuffer()]));
    const link = document.createElement("a");
    link.href = url;
    link.download = name;
    link.click();
    // Not at once: some browsers still need the address when the click returns.
    setTimeout(() => URL.revokeObjectURL(url), 10000);
};
