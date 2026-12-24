using System.Collections.Generic;

namespace CompanionAI_v3.Data
{
    /// <summary>전투 목표물을 처리하면 얻는 것. 앞의 넷은 처리하지 않으면 적을 쓰러뜨려도 소용이 없거나 아예 닿지 못한다.</summary>
    public enum ObjectiveEffect
    {
        StopsRevival,
        PreventsDefeat,
        RemovesProtection,
        /// <summary>끊긴 다리나 막힌 문을 이어 준다. 걸어서 닿을 적이 하나도 없을 때만 목표가 된다.</summary>
        OpensPath,
        StopsReinforcements,
        StopsHarm
    }

    public sealed class ObjectiveInfo
    {
        public readonly ObjectiveEffect Effect;
        /// <summary>같은 전투에서 함께 다루는 목표물 묶음.</summary>
        public readonly string Group;
        /// <summary>하나만 부서지면 곧 복구되므로 묶음 전체를 비슷한 때에 부숴야 한다.</summary>
        public readonly bool DestroyTogether;
        /// <summary>부서지면서 폭발하는 반경(칸). 0 이면 폭발하지 않는다.</summary>
        public readonly int BlastTiles;
        /// <summary>이 대화를 보기 전에 건드리면 이야기가 바뀌는 목표물의 대화 GUID.</summary>
        public readonly string RequiredDialog;
        /// <summary>장치를 쓸 때마다 하나씩 오르는 값이 여기에 이르면 일이 끝난다. 0 이면 값으로 따지지 않는다.</summary>
        public readonly int NeededCount;

        public ObjectiveInfo(ObjectiveEffect effect, string group, bool destroyTogether = false, int blastTiles = 0,
            string requiredDialog = null, int neededCount = 0)
        {
            NeededCount = neededCount;
            Effect = effect;
            Group = group;
            DestroyTogether = destroyTogether;
            BlastTiles = blastTiles;
            RequiredDialog = requiredDialog;
        }

        /// <summary>적을 공격하는 것보다 먼저 해야 하는가.</summary>
        public bool IsUrgent => Effect <= ObjectiveEffect.OpensPath;
    }

    /// <summary>
    /// 처리하면 전투에 이로운 구조물과 조작 장치.
    /// 장치에 연결된 동작 묶음(ActionsHolder)의 GUID 로 알아본다. 동작 묶음은 맵의 물체마다 따로 있어서 물체의 이름표 구실을 한다.
    /// 게임에는 부수면 적이 나오거나 터지는 물체도 많으므로, 원본에서 끝까지 따라가 이로움을 확인한 것만 적는다.
    /// </summary>
    public static class CombatObjectives
    {
        private static readonly Dictionary<string, ObjectiveInfo> _byScript = new Dictionary<string, ObjectiveInfo>();

        static CombatObjectives()
        {
            // 보스 부활 렌즈. 하나만 부서지면 한 라운드 뒤 되살아난다.
            Add(ObjectiveEffect.StopsRevival, "SalisPrime", new[]
            {
                "43f90395478246f6ab782bfd469cb97f",
                "0d0ad308a7a24f62a80e30103f74ea66"
            }, destroyTogether: true);
            // 원자로 제어판. 켜진 수만큼 패배까지의 시간이 줄고 오로라가 무적이 된다.
            Add(ObjectiveEffect.PreventsDefeat, "ArcheotechReactor", new[]
            {
                "a8b53d52cc7f45e5a4241ab52dd001e0",
                "6e2f65e9d2c44a44b22ec7e26fad36d9",
                "88d00c4cb5934263b7424fa1bcdfce55",
                "8be61250249d4bb6a5c6c547699bfd98",
                "be79c04283c94efdbcbde06eff920a1f",
                "87ffe4da45e2410693c8904748761c53"
            });
            // 함교 정지 단추. 누르지 않으면 카운트다운 끝에 패배한다.
            Add(ObjectiveEffect.PreventsDefeat, "BoardedShipBridge", new[]
            {
                "e286f559a0674e919d9d8780e4e6b3bd"
            });
            // 사도의 무적 방패를 유지하는 전지 두 개. 둘 다 꺼야 다음 단계가 시작된다.
            Add(ObjectiveEffect.RemovesProtection, "ForgeHeartApostle", new[]
            {
                "d460e47ec5d14833be4663654d37b2b5",
                "63241b35d5a54d429f0d05a37fddc34f"
            });
            // 소환자를 매 라운드 1000 회복시키는 보호 장치.
            Add(ObjectiveEffect.RemovesProtection, "ForgeHeartHerald", new[]
            {
                "ac1e96d11b1d475093b3182440f23e03"
            });
            // 감독관의 거울 세 개. 모두 깨기 전에는 체력 10% 에서 되살아난다.
            Add(ObjectiveEffect.RemovesProtection, "JailPlanetoid", new[]
            {
                "ce0a1ee58f2f47539d2b048fa3115ca1",
                "8f2c109b0c3e4e57aba5c7c69d567384",
                "a8ee399be7574153ab7f3ca90acd5d81"
            }, requiredDialog: "857e37e3904a47d6af708de609a324c2");
            // 끊긴 다리와 접힌 계단. 원본에서 길을 잇는 일만 하는 것을 확인했다.
            Add(ObjectiveEffect.OpensPath, "Bridge", new[]
            {
                "47e41bbe9a524402bbead216edbc63c8", // BoardedShip
                "5347ca85891841e5b0fa4e309b058488", // ReavingTempestSpire
                "0dc2a4a1334d4f4e930042bf026c05ba", // ReavingTempestSpire
                "be44966eb10942a995b0243ff4c41ca8", // Prison
                "8cc1db85bd0b418386423fa968686d6d", // Prison
                "7b3c5fd18b784c69b1c0806a32f7ec32", // Prison
                "7223bd5f52364d0083e14146b880c2ac", // ForgeHeart
                "a26272d1f0234c9d993fdb437b592fe9" // DLC3_OilPlatform
            });
            // 성소의 적과 아군을 갈라놓는 장벽. 단추 세 개가 같은 동작을 하고, 그중 두 개를 누르면 걷힌다.
            Add(ObjectiveEffect.OpensPath, "GroveSanctum", new[]
            {
                "953842c6f0a34cf291234c522347482c"
            }, neededCount: 2);
            // 사다리를 막은 구조물. 부수면 사다리가 이어진다.
            Add(ObjectiveEffect.OpensPath, "PasqalLadder", new[]
            {
                "3c376ee135b940689489e1a0a84af4ec"
            });
            // 네크론을 매 라운드 불러오는 웜홀 발전기.
            Add(ObjectiveEffect.StopsReinforcements, "CrashedShip", new[]
            {
                "f00709dfb94e4421ab2d3e61221bbcce",
                "0d028d2891e443bdb58ed660bf20a67f"
            });
            // 3라운드마다 적이 나오는 환풍구.
            Add(ObjectiveEffect.StopsReinforcements, "FrozenEnclave", new[]
            {
                "2b57a50248d140dcb57ba7abdeb86ccf",
                "2c61ae135f52443082ed7f461a8545b3",
                "7e03a2e6356a4f10b2df3221b3fd1f92",
                "9e1587ddf4fc4b5d9ca16a86334ada67"
            });
            // 맨드레이크가 나오는 어둠을 막는 등불. 셋 다 켜야 전투가 끝난다.
            Add(ObjectiveEffect.StopsReinforcements, "QuarryWorld", new[]
            {
                "ab27241198914ef2b444b4863e753c5a",
                "95b559a661ba43ba970b15f3120e3f15",
                "34edf424ac294b8891dc55c58554d352"
            });
            // 증원이 나오는 문.
            Add(ObjectiveEffect.StopsReinforcements, "TreasureWorld", new[]
            {
                "a4d42c77f1bf41caac9b08028500e3eb",
                "542a6135dd5a41c5bcd420a13038b157",
                "6e6df26a357c47a7bceb9d5d630e66fc"
            });
            // 돌연변이가 기어 나오는 구멍. 부서지면서 둘레가 폭발한다.
            Add(ObjectiveEffect.StopsReinforcements, "ChaosHulk", new[]
            {
                "1ab7a904e4ff4669bd0f6676d00a9389",
                "1e6c26ed70764ce2a4e15e0db67821dd",
                "c7269285a9a346d3b216560a38bf9472",
                "c260370ef37c4621a3cd0f52573e7a70",
                "1f579336a04243a4a0f2c0ec9c5d03c7"
            }, blastTiles: 3);
            // 적을 회복시키고 아군을 느리게 하는 제단, 매 라운드 아군을 해치는 큰 제단.
            Add(ObjectiveEffect.StopsHarm, "LairCliff", new[]
            {
                "2a3b34e900474c9196890938fffa7183",
                "e8d831fb3dec4ad1a6461f117793cc64",
                "00615a7f4ec64e47a1aee8fea246bcb5"
            });
            // 적을 강하게, 아군을 약하게 하는 너글 지팡이.
            Add(ObjectiveEffect.StopsHarm, "REHold", new[]
            {
                "f1ada7230786423bbd5126b17ac6a0ec",
                "d3ecbd04db9e4ce4b08f65ddf9d1dac8",
                "2614c3f05b9c4f60a028107a31dee234",
                "d99929ff8d354363bc3cb51a750e8667",
                "0dac499a072a44269a59c59cb68e8501"
            });
            // 들어선 아군을 기절시키는 전기 함정의 발전기.
            Add(ObjectiveEffect.StopsHarm, "StryxShed", new[]
            {
                "91e5af3ac30840c0a2a6f3057f9f19e8",
                "6f37c33469754122b2bf2b45d8d6d61c"
            });
            // 방어 포탑을 모두 끄는 장치.
            Add(ObjectiveEffect.StopsHarm, "InquisitorialLibrarium", new[]
            {
                "5b8c76e464634876b19f862e1a3680be"
            });
            // 포탑을 움직이는 발전기.
            Add(ObjectiveEffect.StopsHarm, "EpitaphCrypt", new[]
            {
                "3fb71577c5bc4dfaa527bf5fa658e951",
                "3597c2b18fcb4538b8c3d10e2762659b"
            });
        }

        public static ObjectiveInfo Find(string scriptGuid)
            => scriptGuid != null && _byScript.TryGetValue(scriptGuid, out var info) ? info : null;

        private static void Add(ObjectiveEffect effect, string group, string[] scripts,
            bool destroyTogether = false, int blastTiles = 0, string requiredDialog = null, int neededCount = 0)
        {
            var info = new ObjectiveInfo(effect, group, destroyTogether, blastTiles, requiredDialog, neededCount);
            foreach (var script in scripts) _byScript.Add(script, info);
        }
    }
}
