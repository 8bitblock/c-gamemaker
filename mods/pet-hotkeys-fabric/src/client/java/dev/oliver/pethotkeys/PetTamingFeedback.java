package dev.oliver.pethotkeys;

import java.util.UUID;

/** One pending taming attempt's vanilla acknowledgement, accessed only on the client thread. */
public final class PetTamingFeedback {
    public enum Status {
        NONE,
        FAILURE,
        SUCCESS
    }

    private static UUID target;
    private static Status feedback = Status.NONE;

    private PetTamingFeedback() {
    }

    /** Arm immediately before sending an interaction so older acknowledgements are discarded. */
    public static void arm(UUID entityId) {
        target = entityId;
        feedback = Status.NONE;
    }

    public static void clear() {
        target = null;
        feedback = Status.NONE;
    }

    public static Status status() {
        return feedback;
    }

    /** Vanilla event 6 is failed taming; event 7 is successful taming. */
    public static void observe(UUID entityId, byte event) {
        if (target == null || !target.equals(entityId) || feedback == Status.SUCCESS) {
            return;
        }
        if (event == 7) {
            feedback = Status.SUCCESS;
        } else if (event == 6) {
            feedback = Status.FAILURE;
        }
    }
}
