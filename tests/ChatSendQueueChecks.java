package dev.orbit.launcher.mobile;

final class ChatSendQueueChecks {
    private static void check(boolean ok, String detail) {
        if (!ok) throw new AssertionError(detail);
    }

    public static void main(String[] args) {
        var queue = new ChatSendQueue<String>();
        var file = queue.add("team", "video", true);
        check(queue.start(true, 0) == file, "upload starts");
        var first = queue.add("team", "one", false);
        var second = queue.add("team", "two", false);
        var third = queue.add("other", "three", false);
        check(queue.start(false, 0) == first && queue.start(false, 0) == null, "one text can overlap file");
        check(!queue.discard(file), "do not remove a staged file during upload");
        var id = first.request;
        check(queue.fail(first, "timeout", true, 0, true) == 600 && first.retrying(), "first network backoff");
        check(queue.start(false, 1) == third && queue.complete(third), "other chat can proceed");
        check(queue.start(false, 599) == null, "later message cannot skip the first");
        check(queue.start(false, 600) == first && first.request.equals(id), "same request on retry");
        check(queue.fail(first, "timeout", true, 600, true) == 1800, "back off again");
        check(queue.start(false, 2400) == first && queue.fail(first, "timeout", true, 2400, true) == 0,
            "automatic attempts bounded");
        check(first.waitingForPc() && queue.reconnected() && !queue.reconnected(), "one online signal");
        check(queue.start(false, 2500) == first && first.request.equals(id), "same ID after network loss");
        check(queue.fail(first, "timeout", true, 2500, true) == 0 && !queue.reconnected(), "bounded recovery");
        check(queue.start(false, 4000) == null && queue.pending("team").size() == 3, "retain failed text separately");
        check(queue.retry(first) && queue.start(false, 4000) == first && first.request.equals(id),
            "manual retry reuses id after a lost reply");
        check(queue.complete(first) && !queue.retry(first) && !queue.complete(first), "stale dialog harmless");
        check(queue.start(false, 4001) == second && queue.complete(second), "ordered delivery");
        check(queue.fail(file, "lost", true, 4002, true) == 600 && queue.discard(file), "remove pending attachment");
        check(queue.start(true, 4602) == null && queue.attachments() == 0, "late timer cannot resend");
        for (int i = 0; i < ChatSendQueue.MEDIA_LIMIT; i++) check(queue.add("team", "file", true) != null, "attachment slot");
        check(queue.add("team", "extra", true) == null, "attachment cap");
        for (int i = ChatSendQueue.MEDIA_LIMIT; i < ChatSendQueue.CAPACITY; i++)
            check(queue.add("team", "text", false) != null, "text slot");
        check(queue.full() && queue.add("other", "overflow", false) == null, "bounded pending drafts");
        System.out.println("Chat outbox: parallel lanes, ordering, retry identity, cancellation, stale dialogs and limits passed.");
    }
}
