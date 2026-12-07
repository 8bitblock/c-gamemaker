package dev.oliver.pethotkeys;

import net.minecraft.client.Minecraft;
import net.minecraft.client.player.LocalPlayer;
import net.minecraft.util.Mth;
import net.minecraft.world.InteractionHand;
import net.minecraft.world.InteractionResult;
import net.minecraft.world.entity.EntitySelector;
import net.minecraft.world.entity.Mob;
import net.minecraft.world.entity.player.Input;
import net.minecraft.world.entity.projectile.ProjectileUtil;
import net.minecraft.world.item.ItemStack;
import net.minecraft.world.item.component.SwingAnimation;
import net.minecraft.world.level.ClipContext;
import net.minecraft.world.phys.AABB;
import net.minecraft.world.phys.EntityHitResult;
import net.minecraft.world.phys.HitResult;
import net.minecraft.world.phys.Vec3;

/** Sends ordinary vanilla interactions after applying vanilla reach and picking rules. */
public final class VanillaPetClicks {
    private static final double SURFACE_INSET = 0.0001;

    private VanillaPetClicks() {
    }

    /** Returns a reachable, unobstructed hit on this exact mob, or null. */
    public static EntityHitResult hit(Minecraft client, Mob mob) {
        LocalPlayer player = client.player;
        if (player == null || client.level == null || mob.level() != client.level
                || !mob.isAlive() || mob.isRemoved() || !mob.isPickable()
                || mob.isInvisibleTo(player) || !player.isWithinEntityInteractionRange(mob, 0.0)
                || !client.level.getWorldBorder().isWithinBounds(mob.blockPosition())) {
            return null;
        }

        Vec3 eye = player.getEyePosition();
        AABB bounds = mob.getBoundingBox();
        Vec3 center = bounds.getCenter();
        Vec3 aim;
        if (bounds.contains(eye)) {
            aim = center;
        } else {
            Vec3 surface = new Vec3(
                    Mth.clamp(eye.x, bounds.minX, bounds.maxX),
                    Mth.clamp(eye.y, bounds.minY, bounds.maxY),
                    Mth.clamp(eye.z, bounds.minZ, bounds.maxZ));
            Vec3 inward = center.subtract(surface);
            // Ending just inside the box makes its entry surface intersect the ray reliably.
            aim = surface.add(inward.scale(Math.min(1.0, SURFACE_INSET / inward.length())));
        }

        double distanceSquared = eye.distanceToSqr(aim);
        double reach = player.entityInteractionRange();
        if (distanceSquared > reach * reach) {
            return null;
        }
        if (client.level.clip(new ClipContext(eye, aim,
                ClipContext.Block.OUTLINE, ClipContext.Fluid.NONE, player)).getType() != HitResult.Type.MISS) {
            return null;
        }

        EntityHitResult nearest = ProjectileUtil.getEntityHitResult(
                player, eye, aim, new AABB(eye, aim).inflate(1.0),
                EntitySelector.CAN_BE_PICKED, distanceSquared);
        return nearest != null && nearest.getEntity() == mob ? nearest : null;
    }

    public static void interact(Minecraft client, Mob mob, EntityHitResult hit) {
        LocalPlayer player = client.player;
        if (player == null || client.gameMode == null || client.level == null
                || hit == null || hit.getEntity() != mob || mob.level() != client.level
                || !mob.isAlive() || mob.isRemoved() || player.isSpectator()
                || client.gameMode.isDestroying() || player.isHandsBusy()) {
            return;
        }

        ItemStack held = player.getItemInHand(InteractionHand.MAIN_HAND);
        if (!held.isItemEnabled(client.level.enabledFeatures())) {
            return;
        }
        SwingAnimation animation = held.getInteractAnimation();
        InteractionResult result = client.gameMode.interact(player, mob, hit, InteractionHand.MAIN_HAND);
        if (result instanceof InteractionResult.Success success
                && success.swingSource() == InteractionResult.SwingSource.PREDICTED) {
            player.swing(InteractionHand.MAIN_HAND, animation, false);
        }
    }

    /** Requests the normal sneak-to-dismount action; waits for the server to remove the passenger. */
    public static void requestDismount(Minecraft client) {
        LocalPlayer player = client.player;
        if (player == null || !player.isPassenger()) {
            return;
        }

        Input actual = player.input.keyPresses;
        try {
            player.input.keyPresses = new Input(actual.forward(), actual.backward(), actual.left(), actual.right(),
                    actual.jump(), true, actual.sprint());
            player.sendChanges();
        } finally {
            // Preserve real input, including sticky-sneak preferences. Vanilla sends it on the next tick.
            player.input.keyPresses = actual;
        }
    }
}
