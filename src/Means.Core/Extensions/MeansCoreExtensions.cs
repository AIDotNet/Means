namespace Means.Core;

/// <summary>
/// C# 15 extension indexers providing ergonomic, typed key lookups across Means.Core domain types.
/// </summary>
public static class MeansCoreExtensions
{
    extension(PolicyEvaluationContext context)
    {
        public string? this[string key] => context.TryGetValue(key, out var value) ? value : null;
    }

    extension(BucketReplicationConfiguration configuration)
    {
        public BucketReplicationRule? this[string ruleId]
        {
            get
            {
                foreach (var rule in configuration.Rules)
                {
                    if (string.Equals(rule.Id, ruleId, StringComparison.Ordinal))
                    {
                        return rule;
                    }
                }

                return null;
            }
        }
    }

    extension(IStorageClassPolicy policy)
    {
        public StorageClassProfile? this[string? storageClass] => policy.Resolve(storageClass);
    }

    extension(IBackgroundTaskRegistry registry)
    {
        public BackgroundTaskSnapshot? this[string taskId] => registry.GetTask(taskId);
    }

    extension(BucketSettings settings)
    {
        public string? this[string headerName]
        {
            get
            {
                if (settings.DefaultResponseHeaders is null)
                {
                    return null;
                }

                foreach (var item in settings.DefaultResponseHeaders)
                {
                    if (string.Equals(item.Key, headerName, StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(item.Value))
                    {
                        return item.Value.Trim();
                    }
                }

                return null;
            }
        }
    }

    extension(ClusterTopology topology)
    {
        public ClusterNodeInfo? this[string nodeId]
        {
            get
            {
                foreach (var node in topology.Nodes)
                {
                    if (string.Equals(node.NodeId, nodeId, StringComparison.Ordinal))
                    {
                        return node;
                    }
                }

                return null;
            }
        }
    }

    extension(ClusterNodeInfo node)
    {
        public StorageDiskInfo? this[string diskId]
        {
            get
            {
                foreach (var disk in node.Disks)
                {
                    if (string.Equals(disk.DiskId, diskId, StringComparison.Ordinal))
                    {
                        return disk;
                    }
                }

                return null;
            }
        }
    }

    extension(ObjectTagSet tagSet)
    {
        public string? this[string key] => tagSet.Tags.TryGetValue(key, out var value) ? value : null;
    }

    extension(MeansException exception)
    {
        public string? this[string headerName]
        {
            get
            {
                foreach (var header in exception.ResponseHeaders)
                {
                    if (string.Equals(header.Key, headerName, StringComparison.OrdinalIgnoreCase))
                    {
                        return header.Value;
                    }
                }

                return null;
            }
        }
    }
}
