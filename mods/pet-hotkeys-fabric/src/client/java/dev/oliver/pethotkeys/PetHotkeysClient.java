package dev.oliver.pethotkeys;

import com.mojang.blaze3d.platform.InputConstants;
import net.fabricmc.api.ClientModInitializer;
import net.fabricmc.fabric.api.client.event.lifecycle.v1.ClientTickEvents;
import net.fabricmc.fabric.api.client.keymapping.v1.KeyMappingHelper;
import net.minecraft.client.KeyMapping;
import net.minecraft.resources.Identifier;

public final class PetHotkeysClient implements ClientModInitializer {
    public static final String MOD_ID = "pet_hotkeys";

    @Override
    public void onInitializeClient() {
        KeyMapping.Category category = KeyMapping.Category.register(
                Identifier.fromNamespaceAndPath(MOD_ID, "pets"));
        KeyMapping tame = register("tame", InputConstants.KEY_G, category);
        KeyMapping sit = register("sit", InputConstants.KEY_H, category);
        KeyMapping stand = register("stand", InputConstants.KEY_J, category);

        PetAutomation automation = new PetAutomation();
        KeyMapping[] keys = {tame, sit, stand};
        boolean[] held = new boolean[keys.length];
        ClientTickEvents.END_CLIENT_TICK.register(client -> {
            for (int action = 0; action < keys.length; action++) {
                boolean clicked = false;
                while (keys[action].consumeClick()) clicked = true;
                // Repeating OS key events while held must not start/cancel repeatedly.
                if (clicked && !held[action] && client.player != null && client.gui.screen() == null) {
                    automation.start(client, action);
                }
                held[action] = keys[action].isDown();
            }
            automation.tick(client);
        });
    }

    private static KeyMapping register(String action, int key, KeyMapping.Category category) {
        return KeyMappingHelper.registerKeyMapping(new KeyMapping(
                "key.pet_hotkeys." + action, InputConstants.Type.KEYBOARD, key, category));
    }

}
