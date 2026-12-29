using System.Reflection;
using System.Reflection.Metadata;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Utils.Json;

namespace QCAdjustments;

[Injectable(TypePriority = OnLoadOrder.PostLoad + 1000)] // Load order change from + 1 to + 1000 to deal with good ol' RACE CONDITIONS
public class QCAdjustments(
    TemplateTable templateTable,
    ISptLogger<QCAdjustments> logger,
    ModHelper modHelper) : IOnLoad
{
    private Constants.Config? _config;
    private Dictionary<MongoId, Quest>? _questsDb;

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        var pathToMod = modHelper.GetAbsolutePathToModFolder(Assembly.GetExecutingAssembly());
        try
        {
            _config = modHelper.GetJsonDataFromFile<Constants.Config>(pathToMod, "Config.json");
        }
        catch (Exception e)
        {
            logger.Error(e.Message);
            return Task.CompletedTask;
        }

        _questsDb = templateTable.Quests;

        logger.Info("Beginning quest adjustments");
        if (_config.Gunsmith.Enabled)
        {
            logger.Info("Beginning Gunsmith adjustments");
        }

        foreach (var (questId, quest) in _questsDb)
        {
            if (_config.QuestBlacklist.Contains(quest.Name))
            {
                logger.Info("Skipping quest adjustment for " + quest.Name);
                continue;
            }
            
            // Level adjustment start. Need to look at quest format to find level available for start.
            if (quest.Conditions.AvailableForStart.Count < 1)
            {
                goto Finish;
            }
            
            foreach (var c in quest.Conditions.AvailableForStart)
            {
                StartAdjustments(c, quest.Id, _config, logger);
            }

            Finish:
            if (quest.Conditions.AvailableForFinish.Count < 1)
            {
                goto Gunsmith;
            }
            
            foreach (var qC in quest.Conditions.AvailableForFinish)
            {
                MultipliersAdjustments(qC, _config.Multipliers, logger); 
                KillTargetAdjustments(qC, _config.KillTargets, logger);
            }

            // XP check and adjustment. Could be expanded in the future, should be split into own method.
            if (quest.Rewards != null)
            {
                foreach (var rC in quest.Rewards)
                {
                    foreach (var r in rC.Value)
                    {
                        if (r.Type != RewardType.Experience)
                        {
                            continue;
                        }

                        var e = r.Value ?? 1;
                        e *= _config.Multipliers.Xp;
                        r.Value = Math.Ceiling(e);
                    }
                }
            }

            // Gunsmith config check.
            Gunsmith:
            if (_config.Gunsmith.Enabled is not true)
            {
                continue;
            }
            
            if (GunsmithQuestUtils.GunsmithQuests.ContainsKey(questId))
            {
                GunsmithAdjustments(quest, questId.ToString(), _config.Gunsmith.ReplaceTask, _config.Gunsmith.Kills, logger);
            }
        }

        logger.Success("Finished quest adjustments");
        if (_config.Gunsmith.Enabled)
        {
            logger.Success("Finished Gunsmith adjustments");
        }

        return Task.CompletedTask;
    }

    private static void GunsmithAdjustments(Quest quest, string questId, bool replaceTask, int kills,
        ISptLogger<QCAdjustments> logger)
    {
        var conditions = quest.Conditions.AvailableForFinish;

        // Task condition sanity check
        if (conditions.Count < 1)
        {
            return;
        }

        var questConditions = new List<QuestCondition>();
        var conditionCounter = 0;
        foreach (var c in conditions)
        {
            var currCondition = GunsmithQuestUtils.GunsmithQuests[questId][conditionCounter];
            var taskWeapon = new HashSet<string>();

            // Quest target can be either a list or object, must check for which one it's expecting.
            switch (c.Target)
            {
                case { List: not null, IsList: true }:
                    taskWeapon.Add(c.Target.List[0]);
                    break;
                case { Item: not null, IsItem: true }:
                    taskWeapon.Add(c.Target.Item);
                    break;
            }

            // New condition creation. Grabs corresponding IDs from GunsmithQuestUtils.
            questConditions.Add(new QuestCondition
            {
                Id = currCondition.Id,
                ConditionType = "CounterCreator",
                Counter = new QuestConditionCounter
                {
                    Id = currCondition.Counter.Id,
                    Conditions =
                    [
                        new QuestConditionCounterCondition
                        {
                            Id = currCondition.Counter.Conditions[0].Id,
                            CompareMethod = ">=",
                            ConditionType = "Kills",
                            DynamicLocale = true,
                            ResetOnSessionEnd = false,
                            Target = new ListOrT<string>(null, "Any"),
                            Value = 1,
                            Weapon = taskWeapon
                        }
                    ]
                },
                DynamicLocale = true,
                Type = "Elimination",
                Value = kills
            });
            conditionCounter++;
        }

        // Task replacement, clears array.
        if (replaceTask)
        {
            conditions.Clear();
        }
        
        conditions.AddRange(questConditions);
        quest.Conditions.AvailableForFinish = conditions;
    }

    private static void KillTargetAdjustments(QuestCondition quest, Constants.TargetsConfig targets, ISptLogger<QCAdjustments> logger)
    {
        // Quest type check.
        if (quest.ConditionType != nameof(Constants.ConditionTypes.CounterCreator))
        {
            return;
        }

        // Null check.
        if (quest.Counter?.Conditions is null)
        {
            return;
        }

        foreach (var c in quest.Counter.Conditions)
        {
            // Matching target to enum.
            if (Enum.TryParse<Constants.Targets>(c.Target?.Item, true, out var killTargets))
            {
                // Finding target.
                var t = killTargets switch
                {
                    Constants.Targets.Any => targets.Any.ToString(),
                    Constants.Targets.AnyPmc => targets.AnyPmc.ToString(),
                    Constants.Targets.Bear => targets.Bear.ToString(),
                    Constants.Targets.Savage => targets.Scavs.ToString(),
                    Constants.Targets.Usec => targets.Usec.ToString(),
                    _ => "Any"
                };

                // Changing target
                c.Target = new ListOrT<string>(null, t);
                if(!t.Equals(nameof(Constants.Targets.Savage)))
                    c.SavageRole = null;
            }
        }
    }

    private static void MultipliersAdjustments(QuestCondition condition, Constants.MultipliersConfig multipliers,
        ISptLogger<QCAdjustments> logger)
    {
        // Matching condition type to enum.
        if (!Enum.TryParse<Constants.ConditionTypes>(condition.ConditionType, true, out var conditionType))
        {
            return;
        }
        
        // Finding multiplier
        var m = conditionType switch
        {
            Constants.ConditionTypes.CounterCreator => multipliers.Counter,
            Constants.ConditionTypes.FindItem => multipliers.FindHandover,
            Constants.ConditionTypes.HandoverItem => multipliers.FindHandover,
            Constants.ConditionTypes.LeaveItemAtLocation => multipliers.LeaveAt,
            Constants.ConditionTypes.SellItemToTrader => multipliers.Sell,
            _ => 1.0
        };

        // Applying timer adjustment. -.-
        if (condition.PlantTime is not null and double t)
        {
            t *= multipliers.Timer;
            condition.PlantTime = Math.Round(t);
        }
            
        // Applying multiplier.
        if (condition.Value is double d and > 1.0)
        {
            d *= m;
            condition.Value = Math.Ceiling(d);
        }
        
    }

    private static void StartAdjustments(QuestCondition condition, MongoId questId, Constants.Config config, ISptLogger<QCAdjustments> logger)
    {
        // Level adjustment. Value is multiplied so 0 check is needed.
        if (condition.ConditionType != "Level" || config.Multipliers.Level <= 0)
        {
            goto Itar;
        }
        var l = condition.Value ?? 1;
        l *= config.Multipliers.Level;
        // Inline check against max level for quest level adjustment.
        condition.Value = l > 79 ? 79 : Math.Ceiling(l);

        Itar:
        // Is This A Reference trader loyalty change.
        if (questId != QuestTpl.IS_THIS_A_REFERENCE || condition.ConditionType != "TraderStanding" || config.ItarLoyalty < 0)
        {
            return;
        }
        condition.Value = config.ItarLoyalty;
        logger.Info("Set ITAR Loyalty: " + condition.Value);
    }
}
