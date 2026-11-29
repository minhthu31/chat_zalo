// Reconcile presence when the user returns to this browser tab/window.
let activity;

export function watchPresence(reference) {
    unwatchPresence();
    const notify = () => {
        if (document.visibilityState === 'visible' && document.hasFocus()) {
            reference.invokeMethodAsync('OnPresencePageActivated').catch(() => { });
        }
    };
    window.addEventListener('focus', notify);
    document.addEventListener('visibilitychange', notify);
    activity = notify;
}

export function unwatchPresence() {
    if (!activity) return;
    window.removeEventListener('focus', activity);
    document.removeEventListener('visibilitychange', activity);
    activity = null;
}
