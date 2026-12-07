package dev.oliver.pethotkeys;

import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Comparator;
import java.util.UUID;
import net.minecraft.client.Minecraft;
import net.minecraft.client.multiplayer.ClientLevel;
import net.minecraft.client.multiplayer.PlayerInfo;
import net.minecraft.client.player.LocalPlayer;
import net.minecraft.network.chat.Component;
import net.minecraft.world.entity.Entity;
import net.minecraft.world.entity.Mob;
import net.minecraft.world.phys.EntityHitResult;

/** A bounded queue of ordinary right-clicks. Never writes pet or server state. */
public final class PetAutomation {
    private static final int MAX_RUN_TICKS = 2400;
    private static final int MAX_FEEDS = 64;
    private static final int MAX_MOUNTS = 16;

    private final ArrayDeque<UUID> pending = new ArrayDeque<>();
    private ClientLevel level;
    private LocalPlayer player;
    private UUID target;
    private int action;
    private int ticks;
    private int sentAt;
    private int attempts;
    private int originalSlot;
    private int selectedSlot;
    private int confirmed;
    private int skipped;
    private int missingItems;
    private int clicks;
    private int dismountStarted = -1;
    private boolean active;

    public void start(Minecraft client, int requestedAction) {
        if (requestedAction < 0 || requestedAction > 2) return;
        if (active) {
            boolean sameAction = requestedAction == action;
            cancel(client, "message.pet_hotkeys.cancelled");
            if (sameAction) return;
        }
        if (client.player == null || client.level == null || client.gameMode == null
                || client.gui.screen() != null) return;
        if (client.player.isSpectator() || !client.player.isAlive() || client.player.isPassenger()
                || client.player.isUsingItem() || client.player.isShiftKeyDown()) {
            message(client, "message.pet_hotkeys.not_ready");
            return;
        }

        player = client.player;
        level = client.level;
        action = requestedAction;
        ticks = confirmed = skipped = missingItems = clicks = 0;
        originalSlot = selectedSlot = player.getInventory().getSelectedSlot();
        pending.clear();
        target = null;
        dismountStarted = -1;
        var candidates = new ArrayList<Mob>();
        for (Entity entity : level.entitiesForRendering()) {
            if (entity instanceof Mob mob && PetInteractionRules.needsAction(mob, player, action)
                    && VanillaPetClicks.hit(client, mob) != null) {
                candidates.add(mob);
            }
        }
        candidates.sort(Comparator.comparingDouble(player::distanceToSqr));
        candidates.forEach(mob -> pending.add(mob.getUUID()));
        if (pending.isEmpty()) {
            message(client, "message.pet_hotkeys.none");
            return;
        }
        active = true;
        message(client, "message.pet_hotkeys.started", candidates.size());
    }

    public void tick(Minecraft client) {
        if (!active) return;
        if (client.player != player || client.level != level || client.gameMode == null
                || !player.isAlive() || player.isSpectator()) {
            cancel(client, "message.pet_hotkeys.cancelled");
            return;
        }
        // A manual inventory change, click, menu, or sneak takes control back immediately.
        if (client.gui.screen() != null || player.containerMenu != player.inventoryMenu
                || client.options.keyUse.isDown() || client.options.keyAttack.isDown()
                || client.options.keyShift.isDown() || player.isUsingItem()
                || player.getInventory().getSelectedSlot() != selectedSlot) {
            cancel(client, "message.pet_hotkeys.cancelled");
            return;
        }
        if (++ticks > MAX_RUN_TICKS) {
            skipped += pending.size() + (target == null ? 0 : 1);
            finish(client);
            return;
        }

        if (dismountStarted >= 0) {
            if (!player.isPassenger()) {
                dismountStarted = -1;
                nextTarget();
            } else if (ticks - dismountStarted > Math.max(40, responseDelay(client) * 2)) {
                cancel(client, "message.pet_hotkeys.dismount");
                return;
            } else {
                VanillaPetClicks.requestDismount(client);
                return;
            }
        }

        if (target == null) {
            if (pending.isEmpty()) {
                finish(client);
                return;
            }
            target = pending.removeFirst();
            attempts = 0;
            sentAt = -1;
        }
        Entity entity = level.getEntity(target);
        if (!(entity instanceof Mob mob) || !mob.isAlive() || mob.isRemoved()) {
            skipTarget();
            return;
        }

        boolean mount = PetInteractionRules.requiresMounting(mob, action);
        if (PetInteractionRules.isComplete(mob, player, action)) {
            if (attempts > 0) confirmed++;
            if (mount && player.getVehicle() == mob) {
                dismountStarted = ticks;
                VanillaPetClicks.requestDismount(client);
            } else {
                nextTarget();
            }
            return;
        }
        if (player.isPassenger()) {
            // The server tames a mount while the rider stays aboard, not through extra clicks.
            if (mount && player.getVehicle() == mob && attempts > 0) return;
            cancel(client, "message.pet_hotkeys.not_ready");
            return;
        }

        int responseTicks = responseDelay(client);
        if (sentAt >= 0 && ticks - sentAt < responseTicks) return;
        if (action != 0 && attempts > 0) {
            // Sitting's hidden order is not synced; retrying a toggle can undo the command.
            if (ticks - sentAt >= Math.max(60, responseTicks * 2)) skipTarget();
            return;
        }
        if (action == 0 && !mount && attempts > 0
                && PetTamingFeedback.status() != PetTamingFeedback.Status.FAILURE) {
            // Ping can be stale during server stalls. Only an actual vanilla failure
            // permits another food click; a delayed success must never become a sit toggle.
            if (ticks - sentAt >= Math.max(100, responseTicks * 3)) skipTarget();
            return;
        }
        if (!PetInteractionRules.needsAction(mob, player, action)
                || attempts >= (mount ? MAX_MOUNTS : MAX_FEEDS)) {
            skipTarget();
            return;
        }
        EntityHitResult hit = VanillaPetClicks.hit(client, mob);
        if (hit == null) {
            skipTarget();
            return;
        }
        int slot = suitableSlot(mob);
        if (slot < 0) {
            missingItems++;
            skipTarget();
            return;
        }
        selectedSlot = slot;
        player.getInventory().setSelectedSlot(slot);
        if (action == 0 && !mount) PetTamingFeedback.arm(mob.getUUID());
        // interact() synchronizes the selected slot before sending the vanilla click.
        VanillaPetClicks.interact(client, mob, hit);
        attempts++;
        clicks++;
        sentAt = ticks;
    }

    private int suitableSlot(Mob mob) {
        if (PetInteractionRules.acceptsItem(mob, action, player.getMainHandItem())) return selectedSlot;
        for (int slot = 0; slot < 9; slot++) {
            if (PetInteractionRules.acceptsItem(mob, action, player.getInventory().getItem(slot))) return slot;
        }
        return -1;
    }

    private int responseDelay(Minecraft client) {
        PlayerInfo info = client.getConnection() == null ? null
                : client.getConnection().getPlayerInfo(player.getUUID());
        int ping = info == null ? 0 : Math.max(0, info.getLatency());
        return Math.max(10, Math.min(200, (ping + 49) / 50 * 2 + 6));
    }

    private void nextTarget() {
        PetTamingFeedback.clear();
        target = null;
        attempts = 0;
        sentAt = -1;
    }

    private void skipTarget() {
        skipped++;
        nextTarget();
    }

    private void finish(Minecraft client) {
        stop(client);
        message(client, "message.pet_hotkeys.finished", confirmed, clicks, skipped, missingItems);
    }

    public void cancel(Minecraft client, String reason) {
        stop(client);
        message(client, reason);
    }

    private void stop(Minecraft client) {
        if (player != null && client.player == player && player.getInventory().getSelectedSlot() == selectedSlot) {
            player.getInventory().setSelectedSlot(originalSlot);
        }
        // Only normal input packets were sent; never change sneak-key or toggle settings.
        if (dismountStarted >= 0 && client.player == player) player.sendChanges();
        active = false;
        PetTamingFeedback.clear();
        pending.clear();
        target = null;
        dismountStarted = -1;
    }

    private static void message(Minecraft client, String key, Object... arguments) {
        if (client.player != null) client.player.sendOverlayMessage(Component.translatable(key, arguments));
    }
}
