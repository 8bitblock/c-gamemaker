package dev.oliver.pethotkeys.mixin.client;

import dev.oliver.pethotkeys.PetTamingFeedback;
import net.minecraft.world.entity.TamableAnimal;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfo;

/** Observes the server's normal heart/smoke feedback without altering the entity or packet. */
@Mixin(TamableAnimal.class)
public abstract class TamingFeedbackMixin {
    @Inject(method = "handleEntityEvent", at = @At("HEAD"))
    private void petHotkeys$observeTamingFeedback(byte event, CallbackInfo callback) {
        TamableAnimal pet = (TamableAnimal) (Object) this;
        if (pet.level().isClientSide()) {
            PetTamingFeedback.observe(pet.getUUID(), event);
        }
    }
}
