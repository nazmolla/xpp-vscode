// The server's xpp/bridge actions (MetaModelBridgeServer.DispatchOnMainThread plus where_used, list_tags and tag_references
// in McpStdioServer). scripts/check-bridge-actions.js keeps this list and the server in step.
export const BridgeActions = [
    'create_object', 'read_object', 'read_object_by_path', 'update_object', 'find_object', 'list_objects', 'find_references',
    'get_model_info', 'list_models', 'read_label', 'create_label', 'add_to_project', 'list_project_items', 'remove_from_project',
    'select_project', 'delete_object', 'table_erd', 'incoming_relations', 'type_members', 'label_file_entries', 'save_label',
    'delete_label', 'build', 'get_environment', 'validate_object', 'get_object_type_schema', 'get_form_layout', 'get_form_tree',
    'get_table_fields', 'get_element_tree', 'get_element_properties', 'set_element_property', 'get_node_types', 'add_element_node',
    'delete_element_node', 'rename_element_node', 'duplicate_element_node', 'move_element_node', 'duplicate_object', 'drop_on_node',
    'drop_on_property', 'get_element_method', 'set_element_method', 'get_overrides', 'get_model', 'create_model', 'update_model',
    'list_packages', 'dump_element', 'complete_source', 'export_project', 'inspect_project_package', 'import_project', 'table_data_shape', 'describe_data_model', 'generate_data_dictionary', 'plan_fabric_link', 'assess_bi_migration', 'generate_semantic_model', 'draft_bi_security', 'analyze_performance', 'extension_compatibility', 'wrapper_drift', 'extension_collisions', 'checkpoint_entries', 'revert_checkpoint', 'best_practice', 'create_package', 'sync_tables', 'replace_references',
    'where_used', 'list_tags', 'tag_references', 'label_usage', 'element_dependencies',
    'project_references', 'add_reference', 'remove_reference',
    'report_info', 'get_report_design', 'set_report_design', 'render_report', 'create_precision_design', 'add_report_data_region', 'report_datasource_schema', 'set_report_dataset_query',
    'list_form_patterns', 'apply_form_pattern',
    'check_conformance', 'fix_conformance',
    'classify_ownership', 'get_model_profile',
    'inspect_task_recording', 'import_task_recording',
] as const;

export type BridgeAction = typeof BridgeActions[number];

/** What every bridge action returns; the other members depend on the action. */
export interface BridgeResult {
    success: boolean;
    message?: string;
    [member: string]: any;
}
