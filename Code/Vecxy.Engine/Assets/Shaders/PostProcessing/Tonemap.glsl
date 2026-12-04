#type vertex
#version 330 core
layout(location = 0) in vec2 aPosition;
layout(location = 1) in vec2 aTexCoord;
uniform mat4 uTransform;
out vec2 vTexCoord;
void main() { vTexCoord = aTexCoord; gl_Position = uTransform * vec4(aPosition, 0.0, 1.0); }
#type fragment
#version 330 core
in vec2 vTexCoord;
out vec4 oColor;

uniform sampler2D uSceneTexture;
uniform int uHdr;
uniform int uTonemapping;
uniform float uExposureCompensation;
void main()
{
    vec4 scene = texture(uSceneTexture, vTexCoord);
    vec3 color = max(scene.rgb, vec3(0.0));
    if (uHdr != 0)
    {
        color *= exp2(uExposureCompensation);
        if (uTonemapping == 1) color = 1.0 - exp(-color);
        else if (uTonemapping == 2) color = color / (1.0 + color);
        else if (uTonemapping == 3)
            color = clamp((color * (2.51 * color + 0.03)) / (color * (2.43 * color + 0.59) + 0.14), 0.0, 1.0);
        color = pow(color, vec3(1.0 / 2.2));
    }
    oColor = vec4(color, scene.a);
}
