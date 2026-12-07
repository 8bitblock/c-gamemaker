package dev.oliver.pethotkeys;

import net.minecraft.tags.ItemTags;
import net.minecraft.world.entity.Mob;
import net.minecraft.world.entity.TamableAnimal;
import net.minecraft.world.entity.animal.equine.Donkey;
import net.minecraft.world.entity.animal.equine.Horse;
import net.minecraft.world.entity.animal.equine.Llama;
import net.minecraft.world.entity.animal.equine.Mule;
import net.minecraft.world.entity.animal.equine.AbstractHorse;
import net.minecraft.world.entity.animal.equine.TraderLlama;
import net.minecraft.world.entity.animal.equine.ZombieHorse;
import net.minecraft.world.entity.animal.feline.Cat;
import net.minecraft.world.entity.animal.nautilus.AbstractNautilus;
import net.minecraft.world.entity.animal.parrot.Parrot;
import net.minecraft.world.entity.animal.wolf.Wolf;
import net.minecraft.world.entity.npc.wanderingtrader.WanderingTrader;
import net.minecraft.world.entity.player.Player;
import net.minecraft.world.item.ItemStack;
import net.minecraft.world.item.Items;

/** Read-only decisions for normal client interactions; never changes an entity or inventory. */
public final class PetInteractionRules {
    private static final int TAME = 0;
    private static final int SIT = 1;
    private static final int STAND = 2;

    private PetInteractionRules() {
    }

    /** Whether a supported mob currently needs and can accept the requested normal interaction. */
    public static boolean needsAction(Mob mob, Player player, int action) {
        if (!isAvailable(mob) || player == null) {
            return false;
        }

        if (action == TAME) {
            if (isSupportedMount(mob)) {
                AbstractHorse horse = (AbstractHorse) mob;
                // Horse ownership is not synchronized to clients. Its tame flag is, so an
                // already-tamed mount must always be left alone, regardless of apparent owner.
                return !horse.isTamed() && !horse.isBaby() && !horse.isVehicle()
                        && !player.isPassenger()
                        && !(horse instanceof TraderLlama
                            && horse.getLeashHolder() instanceof WanderingTrader);
            }
            if (!(mob instanceof TamableAnimal pet) || !isSupportedTamingPet(pet)
                    || pet.isTame() || pet.getOwnerReference() != null) {
                return false;
            }
            if (pet instanceof Wolf wolf && wolf.isAngry()) {
                return false;
            }
            // Baby nautiluses take the ordinary animal-feeding branch, never the taming branch.
            return !(pet instanceof AbstractNautilus) || !pet.isBaby();
        }

        if ((action == SIT || action == STAND) && isOwnedSittingPet(mob, player)) {
            TamableAnimal pet = (TamableAnimal) mob;
            // Vanilla rejects parrot sit toggles while flying. The client's ordered-to-sit
            // field is not synchronized: only the visible pose is authoritative here.
            return (!(pet instanceof Parrot) || pet.onGround())
                    && pet.isInSittingPose() != (action == SIT);
        }
        return false;
    }

    /** Only accepts items used by the verified vanilla interaction branch for this family. */
    public static boolean acceptsItem(Mob mob, int action, ItemStack stack) {
        if (stack == null) {
            return false;
        }
        if (action == SIT || action == STAND) {
            // Empty hands avoid feeding, dyeing collars, equipping armor, or poisoning parrots.
            return supportsSitting(mob) && stack.isEmpty();
        }
        if (action != TAME) {
            return false;
        }
        if (isSupportedMount(mob)) {
            return stack.isEmpty();
        }
        if (stack.isEmpty()) {
            return false;
        }
        if (mob instanceof Wolf) {
            return stack.is(Items.BONE);
        }
        if (mob instanceof Cat) {
            return stack.is(ItemTags.CAT_FOOD);
        }
        if (mob instanceof Parrot) {
            return stack.is(ItemTags.PARROT_FOOD) && !stack.is(ItemTags.PARROT_POISONOUS_FOOD);
        }
        if (mob instanceof AbstractNautilus) {
            return stack.is(ItemTags.NAUTILUS_TAMING_ITEMS);
        }
        return false;
    }

    /** Mount taming requires riding until success or bucking, rather than repeated food clicks. */
    public static boolean requiresMounting(Mob mob, int action) {
        return action == TAME && isSupportedMount(mob);
    }

    /** Observes server-synchronized state; callers must wait for the server response after clicking. */
    public static boolean isComplete(Mob mob, Player player, int action) {
        if (!isAvailable(mob) || player == null) {
            return false;
        }
        if (action == TAME) {
            if (isSupportedMount(mob)) {
                return ((AbstractHorse) mob).isTamed();
            }
            return mob instanceof TamableAnimal pet && isSupportedTamingPet(pet)
                    && pet.isTame() && isOwnedBy(pet, player);
        }
        return (action == SIT || action == STAND) && isOwnedSittingPet(mob, player)
                && ((TamableAnimal) mob).isInSittingPose() == (action == SIT);
    }

    private static boolean isAvailable(Mob mob) {
        return mob != null && mob.isAlive() && !mob.isRemoved();
    }

    private static boolean isSupportedTamingPet(TamableAnimal pet) {
        return supportsSitting(pet) || pet instanceof AbstractNautilus;
    }

    private static boolean supportsSitting(Mob mob) {
        return mob instanceof Wolf || mob instanceof Cat || mob instanceof Parrot;
    }

    private static boolean isOwnedSittingPet(Mob mob, Player player) {
        return supportsSitting(mob) && mob instanceof TamableAnimal pet
                && pet.isTame() && isOwnedBy(pet, player);
    }

    private static boolean isOwnedBy(TamableAnimal pet, Player player) {
        return pet.getOwnerReference() != null && pet.getOwnerReference().matches(player);
    }

    private static boolean isSupportedMount(Mob mob) {
        // Includes TraderLlama through Llama. Camels need no taming; skeleton horses cannot
        // be normally tamed. Other custom horse implementations need explicit integration.
        return mob instanceof Horse || mob instanceof Donkey || mob instanceof Mule
                || mob instanceof Llama || mob instanceof ZombieHorse;
    }
}
