// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) LibreHardwareMonitor and Contributors.
// Partial Copyright (C) Michael Möller <mmoeller@openhardwaremonitor.org> and Contributors.
// All Rights Reserved.
// Adapted from LibreHardwareMonitor


namespace ZenStates.Core.Hardware.Motherboard
{
    public enum Model
    {
        // ASRock
        A320M_HDV,
        AB350_Pro4,
        AB350M,
        AB350M_HDV,
        AB350M_Pro4,
        B450_Pro4,
        B450_Steel_Legend,
        B450M_Pro4,
        B450M_Pro4_R2_0,
        B550M_Pro4,
        B450M_Steel_Legend,
        Fatal1ty_AB350_Gaming_K4,
        X570_Pro4,
        X570_Taichi,
        X570_Phantom_Gaming_ITX,
        X570_Phantom_Gaming_4,
        B650M_C,
        B850M_STEEL_LEGEND_WIFI,
        X870E_TAICHI,
        X870E_NOVA_WIFI,
        B850I_LIGHTNING_WIFI,
        B650M_HDV_M_2,

        // ASUS
        ROG_CROSSHAIR_VI_HERO,
        ROG_CROSSHAIR_VIII_HERO,
        ROG_CROSSHAIR_VIII_HERO_WIFI,
        ROG_CROSSHAIR_VIII_DARK_HERO,
        ROG_CROSSHAIR_VIII_FORMULA,
        ROG_CROSSHAIR_VIII_IMPACT,
        ROG_STRIX_X470_I,
        ROG_STRIX_B450_F_GAMING,
        ROG_CROSSHAIR_X670E_EXTREME,
        ROG_CROSSHAIR_X670E_HERO,
        ROG_CROSSHAIR_X870E_HERO_BTF,
        ROG_CROSSHAIR_X670E_GENE,
        ROG_STRIX_X670E_A_GAMING_WIFI,
        ROG_STRIX_X670E_E_GAMING_WIFI,
        ROG_STRIX_X670E_F_GAMING_WIFI,
        PROART_X670E_CREATOR_WIFI,
        ROG_STRIX_X570_E_GAMING,
        ROG_STRIX_X570_E_GAMING_WIFI_II,
        ROG_STRIX_X570_F_GAMING,
        ROG_STRIX_X570_I_GAMING,
        ROG_STRIX_B550_E_GAMING,
        ROG_STRIX_B550_F_GAMING_WIFI,
        ROG_STRIX_B550_I_GAMING,
        ROG_STRIX_B850_A_GAMING_WIFI,
        ROG_STRIX_B850_E_GAMING_WIFI,
        ROG_STRIX_B850_I_GAMING_WIFI,
        PRIME_B650_PLUS,
        PRIME_X370_PRO,
        PRIME_X470_PRO,
        PRIME_X570_PRO,
        PROART_X570_CREATOR_WIFI,
        PRO_WS_X570_ACE,
        ROG_ZENITH_EXTREME,
        ROG_ZENITH_II_EXTREME,
        TUF_X470_PLUS_GAMING,
        TUF_GAMING_X870_PLUS_WIFI,
        TUF_GAMING_X570_PLUS_WIFI,
        TUF_GAMING_B550M_PLUS_WIFI,
        ROG_STRIX_X870_I_GAMING_WIFI,
        PRIME_X870_P,
        ROG_CROSSHAIR_X870E_APEX,
        ROG_CROSSHAIR_X870E_HERO,
        ROG_CROSSHAIR_X870E_DARK_HERO,
        ROG_CROSSHAIR_X870E_GLACIAL,
        ROG_STRIX_X870E_E_GAMING_WIFI,
        ROG_STRIX_X870E_H_GAMING_WIFI7,
        ROG_STRIX_X870_F_GAMING_WIFI,
        PROART_X870E_CREATOR_WIFI,
        TUF_GAMING_B450_PLUS_II,
        TUF_GAMING_B850_BTF_WIFI_W,
        TUF_GAMING_B850M_PLUS_II,
        TUF_GAMING_X870_PRO_WIFI7_W,
        ROG_STRIX_X870E_A_GAMING_WIFI7,

        //BIOSTAR
        B660GTN,
        X670E_Valkyrie,

        // MSI
        B350_Gaming_Plus,
        B360M_PRO_VDH,
        B450A_PRO,
        B550A_PRO,
        B650M_Gaming_Plus_Wifi,
        B650_TOMAHAWK_WIFI,
        X570_Gaming_Plus,
        X570_MS7C35,
        B850M_MORTAR,
        B850M_MORTAR_WIFI,
        B850_GAMING_PLUS_WIFI,
        B850_GAMING_PLUS_WIFI6E,
        B850_GAMING_PLUS_WIFI_PZ,
        B850M_GAMING_PLUS_WIFI,
        B850M_GAMING_PLUS_WIFI6E,
        B850_TOMAHAWK_WIFI,
        B850_TOMAHAWK_MAX_WIFI,
        B650M_PROJECT_ZERO,
        B850P_PRO_WIFI,
        B850MA_PRO_WIFI,
        B850MA_PRO_WIFI_PZ,
        B850MP_PRO_WIFI,
        B850_EDGE_TI_WIFI,
        B850I_EDGE_TI_WIFI,
        B850MPOWER,
        X870_GAMING_PLUS_WIFI,
        X870E_GAMING_PLUS_WIFI,
        X870_TOMAHAWK_WIFI,
        X870E_TOMAHAWK_WIFI,
        X870E_TOMAHAWK_MAX_WIFI_PZ,
        X870E_GODLIKE,
        X870P_PRO_WIFI,
        X870EP_PRO_WIFI,
        X870E_CARBON_WIFI,
        X870E_EDGE_TI_WIFI,
        X870E_ACE_MAX,
        X870E_UNIFY_X_MAX,
        B850S_PRO_WIFI6E,

        // Gigabyte
        AB350_Gaming_3,
        AX370_Gaming_5,
        AX370_Gaming_K7,
        A320M_S2H_CF,
        B550_AORUS_MASTER,
        B550_AORUS_PRO,
        B550_AORUS_PRO_AC,
        B550_AORUS_PRO_AX,
        B550_VISION_D,
        B550_AORUS_ELITE,
        B550_AORUS_ELITE_AX,
        B550_GAMING_X,
        B550_UD_AC,
        B550M_AORUS_PRO,
        B550M_AORUS_PRO_AX,
        B550M_AORUS_ELITE,
        B550M_GAMING,
        B550M_DS3H,
        B550M_DS3H_AC,
        B550M_S2H,
        B550M_H,
        B550I_AORUS_PRO_AX,
        B650_EAGLE_AX,
        B450_AORUS_M,
        B450_AORUS_PRO,
        B450_GAMING_X,
        B450_AORUS_ELITE,
        B450M_AORUS_ELITE,
        B450M_GAMING,
        B450_I_AORUS_PRO_WIFI,
        B450M_DS3H,
        B450M_S2H,
        B450M_H,
        B450M_K,
        X470_AORUS_GAMING_7_WIFI,
        X570_AORUS_MASTER,
        X570_AORUS_PRO,
        X570_GAMING_X,
        X570_AORUS_ULTRA,
        X570_AORUS_ELITE,
        B650_AORUS_ELITE,
        B650_AORUS_ELITE_AX,
        B650_AORUS_ELITE_V2,
        B650_AORUS_ELITE_AX_V2,
        B650_AORUS_ELITE_AX_ICE,
        B650_GAMING_X_AX,
        B650E_AORUS_ELITE_AX_ICE,
        B650M_AORUS_PRO,
        B650M_AORUS_PRO_AX,
        B650M_AORUS_ELITE,
        B650M_AORUS_ELITE_AX,
        B650I_AX,
        X670E_AORUS_XTREME,
        X870E_AORUS_PRO,
        X870E_AORUS_PRO_ICE,
        X870E_AORUS_XTREME_AI_TOP,
        X870_AORUS_ELITE_WIFI7,
        X870_AORUS_ELITE_WIFI7_ICE,
        X670_AORUS_ELITE_AX,
        B850M_FORCE, // There are several B850M FORCE models, will use a generic one for all of them
        X870_AORUS_ELITE_X3D_ICE,

        // Framework
        FRANBMCP03, // Intel Core i5-1135G7
        FRANBMCP06, // Intel Core i7-1165G7
        FRANBMCP08, // Intel Core i7-1185G7
        FRANBMCP0A, // Intel Core i5-1135G7
        FRANBMCP0B, // Intel Core i7-1165G7
        FRANBMCP0C, // Intel Core i7-1185G7
        FRANGACP04, // Intel Core i5-1240P
        FRANGACP06, // Intel Core i7-1260P
        FRANGACP08, // Intel Core i7-1280P
        FRANMACP04, // Intel Core i5-1240P
        FRANMACP06, // Intel Core i7-1260P
        FRANMACP08, // Intel Core i7-1280P
        FRANMBCP04, // Intel Core i5-1240P Chromebook?
        FRANMCCP04, // Intel Core i5-1340P
        FRANMCCP06, // Intel Core i7-1360P
        FRANMCCP07, // Intel Core i7-1370P
        FRANMDCP05, // FW13 AMD Ryzen 5 7640U
        FRANMDCP07, // FW13 AMD Ryzen 7 7840U
        FRANMECP02, // FW13 Intel Core Ultra 5 125H
        FRANMECP05, // FW13 Intel Core Ultra 7 155H
        FRANMECP06, // FW13 Intel Core Ultra 7 165H
        FRANMZCP07, // FW16 AMD Ryzen 7 7840HS
        FRANMZCP09, // FW16 AMD Ryzen 9 7940HS
        FRANMFCP02, // Desktop AMD RYZEN AI MAX 385
        FRANMFCP04, // Desktop AMD RYZEN AI MAX+ 395
        FRANMFCP06, // Desktop AMD RYZEN AI MAX+ 395
        FRAPMACP03, // FW12 Intel Core i3-1315U
        FRAPMACP05, // FW12 Intel Core i5-1334U
        FRANMGCP05, // FW13 AMD Ryzen AI 5 340
        FRANMGCP07, // FW13 AMD Ryzen AI 7 350
        FRANMGCP09, // FW13 AMD Ryzen AI 9 HX 370

        // Unknown
        Unknown
    }
}
