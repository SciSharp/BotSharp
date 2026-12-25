# Health Vietnam MCP

Use [Health Vietnam MCP](https://github.com/healthvietnam/healthvietnam.com) to add 12 read-only clinical calculator, medical reference, and healthcare directory tools to a BotSharp agent over keyless Streamable HTTP (`https://healthvietnam.com/mcp`).

The [example configuration](https://github.com/SciSharp/BotSharp/blob/master/docs/mcp/health-vietnam.json) enables a `health-vietnam` server with no API key required.

> **Privacy note:** Do not send identifiable patient records or protected health information (PHI) to the public remote endpoint. Keep inputs anonymized; medical calculators (such as WHO Asia-Pacific BMI/TDEE, CKD-EPI 2021 eGFR, and ADAG HbA1c→eAG) are for educational and informational reference.

## Available tools

- `search_medical_guides`, `get_medical_knowledge_graph`, `search_medical_hubs`, `list_health_topics`
- `recommend_clinical_tools`, `calculate_health_metric`, `get_clinical_methodology`, `get_health_quiz_methodology`
- `calculate_vn_salary_benefits`, `search_medical_directory`, `search_healthcare_jobs`, `get_career_knowledge_graph`

## Configuration

Copy the `health-vietnam` entry from `docs/mcp/health-vietnam.json` into your `appsettings.json` under `MCP:McpServerConfigs`, or load the file directly when testing locally. Disable the server at any time with `"Enabled": false`.
