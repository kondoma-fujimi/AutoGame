window.codeNavigation = (() => {
    let dotNetReference;
    const pendingMessages = [];

    function dispatch(message) {
        if (!dotNetReference) {
            pendingMessages.push(message);
            return;
        }

        let invocation;
        if (message.type === "folder-selected") {
            invocation = dotNetReference.invokeMethodAsync("LoadFolderFromDesktop", message.path);
        } else if (message.type === "status") {
            invocation = dotNetReference.invokeMethodAsync("ShowDesktopStatus", message.message);
        }

        if (invocation) {
            invocation.catch(error => console.error("Desktop message handling failed.", error));
        }
    }

    return {
        registerCallbacks(reference) {
            dotNetReference = reference;
            while (pendingMessages.length > 0) {
                dispatch(pendingMessages.shift());
            }
        },
        receiveMessage(message) {
            dispatch(message);
        }
    };
})();
